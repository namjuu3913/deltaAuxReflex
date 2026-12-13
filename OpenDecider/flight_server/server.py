"""OpenDecider decision server (UDP, low latency)

For an English sentence from the game (+ optional state), returns the OpenDecider answers to a fixed question set as a **number array**.
Role split: NIL = tactical judgement only (tactical: evade the missile or not). Natural-language commands and target priority are the LLM's job.
(Requests are processed one at a time, so mixing in other sets delays tactical answers on small FP8 (50-100 ms per set).)

  python server.py                         # default: tactical set only, opendecider-small FP8, DECISION_BASE_URL (127.0.0.1:4300), DECISION_GPU, DECISION_CPUS
  python server.py --all-sets              # old layout (pilot + tactical + priority, for the Godot reference NIL console)
  python server.py --model manjunathshiva/opendecider-nano --all-sets   # the old nano server, unchanged

How latency is kept low
  - The question sets are fixed, so input lengths are snapped to a few buckets (--buckets), and the encoder forward
    for each bucket is captured as a CUDA Graph up front -> kernel launch overhead (~10 ms at small batch) disappears and latency is steady.
  - If the state sentence is longer than the largest bucket, the state is truncated to fit (choices are always kept).
  - While idle, the smallest graph is replayed every --keepwarm-ms (default 100 ms) so the GPU does not drop into power saving
    (measured on a 5060: after 0.4 s idle the next request costs +70 ms; a 100 ms keep-warm removes that at ~4% GPU load).
  - The process is pinned to the chosen GPU (CUDA_VISIBLE_DEVICES), CPU cores (affinity) and high priority.

──────────────── UDP protocol (little endian) ────────────────
Request: one UTF-8 JSON datagram
  {"id": 7, "text": "break left, missile inbound", "state": {"alt_m": 320, "speed_mps": 85}}
     id     : u32-range integer, echoed back in the response
     text   : pilot command (English recommended - the model is English-only)
     state  : (optional) situation info shown to the model as well
     reply  : (optional) "json" = human-readable JSON response (debug)
     set    : (optional) question set name. Default "pilot" (pilot natural-language commands, flight_questions.json)
              "tactical" = threat assessment (tactical_questions.json) - the game builds the situation sentence
              "priority" = target priority (priority_questions.json) - one sentence per visible enemy
  {"cmd": "schema", "set": "tactical"}  → JSON: slot names/order and questions of that set (pilot if set is omitted)
  {"cmd": "ping"}    → JSON: {"ok": true}

Response (default, binary):
  header  '<4sIBBHf'  = magic b"ODR1", id u32, status u8 (0 OK, 1 bad request, 2 internal error),
                        reserved u8, n u16 (number count), latency_ms f32 (server-side processing time)
  body    n × float32 - slot order from {"cmd": "schema"} (question order × each question's outputs order)

Output kinds
  index       choice/score: index of the most likely option (criteria order, from 0)
  confidence  probability of that option
  expected    score: expected step index (probability-weighted mean)
  value       score: probability-weighted mean of the values table (e.g. an angle)
  prob        noul: probability of "yes"
  p:<option>  probability of that option
"""
from __future__ import annotations

import argparse
import json
import os
import socket
import struct
import sys
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
HEADER = struct.Struct("<4sIBBHf")
DEFAULT_MODEL = "manjunathshiva/opendecider-small"
MAGIC = b"ODR1"
OK, BAD_REQUEST, INTERNAL_ERROR = 0, 1, 2


# ─────────────────────────────────────────────
#  .env (repo root) — DECISION_BASE_URL / DECISION_MODEL / DECISION_GPU / DECISION_CPUS
#  Command-line flags still override everything.
# ─────────────────────────────────────────────
def _load_dotenv() -> None:
    for path in (os.environ.get("DOTENV_PATH"), HERE.parent.parent / ".env"):
        if not path or not Path(path).is_file():
            continue
        for raw in Path(path).read_text(encoding="utf-8").splitlines():
            line = raw.strip()
            if not line or line.startswith("#"):
                continue
            key, sep, val = line.removeprefix("export ").partition("=")
            val = val.strip()
            if val.startswith("#"):
                val = ""
            elif len(val) >= 2 and val[0] in "\"'" and val[-1] == val[0]:
                val = val[1:-1]
            elif " #" in val:
                val = val.split(" #", 1)[0].rstrip()
            if sep and key.strip() and key.strip() not in os.environ:
                os.environ[key.strip()] = val
        return


def _decision_host_port() -> tuple[str, int]:
    """DECISION_BASE_URL=udp://host:port -> bind address (default 127.0.0.1:4300)."""
    from urllib.parse import urlparse
    url = os.environ.get("DECISION_BASE_URL", "").strip() or "udp://127.0.0.1:4300"
    u = urlparse(url if "://" in url else "udp://" + url)
    return (u.hostname or "127.0.0.1"), (u.port or 4300)


_load_dotenv()


def parse_args() -> argparse.Namespace:
    p = argparse.ArgumentParser(description="OpenDecider flight command server (UDP)")
    p.add_argument("--config", default="",
                   help='question file for the "pilot" set (natural-language commands). Default: none - natural-language commands and target priority are the LLM\'s job, '
                        'NIL handles tactical only (requests are processed in line, so other sets must not delay tactical answers)')
    p.add_argument("--sets", default="tactical=" + str(HERE / "tactical_questions.json"),
                   help="question sets: name=file[,name=file...] (one shared model, one CUDA Graph per set)")
    p.add_argument("--all-sets", action="store_true",
                   help="old layout: pilot(flight_questions.json) + tactical + priority (for the Godot reference NIL console and priority)")
    host, port = _decision_host_port()
    p.add_argument("--model", default=os.environ.get("DECISION_MODEL") or None,
                   help="model name/path (default: DECISION_MODEL, else the question file's model)")
    p.add_argument("--host", default=host, help="bind address (default: host of DECISION_BASE_URL)")
    p.add_argument("--port", type=int, default=port, help="UDP port (default: port of DECISION_BASE_URL)")
    p.add_argument("--gpu", default=os.environ.get("DECISION_GPU", "0"),
                   help="GPU index (nvidia-smi / PCI order), 'cpu' = run on CPU (default: DECISION_GPU or 0)")
    p.add_argument("--cpus", default=os.environ.get("DECISION_CPUS", ""),
                   help="logical CPUs to pin, e.g. 20-23 or 20,21; empty = no pinning (default: DECISION_CPUS)")
    p.add_argument("--threads", type=int, default=2, help="PyTorch CPU threads")
    p.add_argument("--dtype", default="bfloat16", choices=["bfloat16", "float32"], help="nano only")
    p.add_argument("--buckets", default="64,96,128,192", help="nano: input length buckets (tokens), one CUDA Graph per bucket")
    p.add_argument("--quant", default="fp8", choices=["fp8", "bf16"],
                   help="small only: fp8 = e4m3 weights (per-channel scale) + dynamic activations, FP8 tensor cores (fits an 8 GB 5060). "
                        "bf16 = reference (for comparison; ~8 GB, does not fit a 5060)")
    p.add_argument("--weight-scale", default="tensor", choices=["tensor", "channel"],
                   help="fp8 weight scale: tensor = folded into _scaled_mm (fast), channel = per output channel (one more multiply on the output)")
    p.add_argument("--small-buckets", default="160,224,288,384",
                   help="small: input length buckets (tokens, rounded up to multiples of 16). Longer than nano because the prompt is a chat template + option list")
    p.add_argument("--no-graph", action="store_true", help="disable CUDA Graphs (debug / comparison)")
    p.add_argument("--keepwarm-ms", type=float, default=100.0,
                   help="GPU keep-warm interval while idle, 0 = off. After 0.4 s idle a 5060 drops into power saving and the first request takes ~70 ms longer")
    p.add_argument("--log", default="", help="per-request CSV log path (empty = off)")
    p.add_argument("--quiet", action="store_true", help="no console line per request")
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")  # non-ASCII output on cp1252 consoles
    return p.parse_args()


# ─────────────────────────────────────────────
#  Process pinning (before importing torch)
# ─────────────────────────────────────────────
def parse_cpus(spec: str) -> list[int]:
    cpus: list[int] = []
    for part in spec.replace(" ", "").split(","):
        if not part:
            continue
        if "-" in part:
            a, b = part.split("-")
            cpus += list(range(int(a), int(b) + 1))
        else:
            cpus.append(int(part))
    return sorted(set(cpus))


def pin_process(cpus: list[int]) -> str:
    """CPU affinity + high priority. The server keeps running if this fails."""
    msgs = []
    if cpus:
        try:
            if os.name == "nt":
                import ctypes
                k32 = ctypes.windll.kernel32
                k32.GetCurrentProcess.restype = ctypes.c_void_p
                h = k32.GetCurrentProcess()
                mask = 0
                for c in cpus:
                    mask |= 1 << c
                if not k32.SetProcessAffinityMask(ctypes.c_void_p(h), ctypes.c_size_t(mask)):
                    raise OSError(ctypes.get_last_error())
                msgs.append(f"affinity=0x{mask:X}")
            else:
                os.sched_setaffinity(0, cpus)
                msgs.append(f"affinity={cpus}")
        except Exception as e:  # noqa: BLE001
            msgs.append(f"affinity failed ({e})")
    try:
        if os.name == "nt":
            import ctypes
            k32 = ctypes.windll.kernel32
            k32.GetCurrentProcess.restype = ctypes.c_void_p
            HIGH_PRIORITY_CLASS = 0x80
            k32.SetPriorityClass(ctypes.c_void_p(k32.GetCurrentProcess()), HIGH_PRIORITY_CLASS)
            msgs.append("priority=HIGH")
        else:
            os.nice(-5)
            msgs.append("nice=-5")
    except Exception as e:  # noqa: BLE001
        msgs.append(f"priority failed ({e})")
    return ", ".join(msgs)


# ─────────────────────────────────────────────
#  Common: per-question probabilities -> slot numbers
# ─────────────────────────────────────────────
class _Numbers:
    qs: dict
    names: list
    outputs: dict
    values: dict

    def _slot_names(self) -> list[str]:
        out = []
        for k in self.names:
            for o in self.outputs[k]:
                out.append(f"{k}.{o}")
        return out

    def to_numbers(self, probs: list[dict]) -> tuple[list[float], dict]:
        """Per-question probabilities -> slot number array + human-readable summary"""
        nums, summary = [], {}
        for (k, q), p in zip(self.qs.items(), probs):
            keys = list(p)
            top = max(keys, key=p.get)
            top_i = keys.index(top)
            vals = self.values[k]
            expected = sum(i * p[o] for i, o in enumerate(keys))
            value = sum(v * p[o] for v, o in zip(vals, keys)) if vals else expected
            if q["type"] == "noul":
                summary[k] = round(p["yes"], 3)
            elif q["type"] == "score":
                summary[k] = {"level": q["criteria"][top_i], "value": round(value, 3), "confidence": round(p[top], 3)}
            else:
                summary[k] = {"choice": top, "confidence": round(p[top], 3)}
            for o in self.outputs[k]:
                if o == "index":
                    nums.append(float(top_i))
                elif o == "confidence":
                    nums.append(float(p[top]))
                elif o == "expected":
                    nums.append(float(expected))
                elif o == "value":
                    nums.append(float(value))
                elif o == "prob":
                    nums.append(float(p.get("yes", 0.0)))
                elif o.startswith("p:"):
                    nums.append(float(p.get(o[2:], 0.0)))
                else:
                    raise ValueError(f"unknown output {o!r} for question {k!r}")
        return nums, summary

    def _load_questions(self, config: dict, prepare) -> None:
        from opendecider.questions import options
        raw_q = {k: {kk: vv for kk, vv in v.items() if kk not in ("outputs", "values")}
                 for k, v in config["questions"].items()}
        self.qs = prepare(raw_q)
        self.names = list(self.qs)
        self.opts = [options(q) for q in self.qs.values()]
        self.outputs = {k: config["questions"][k].get("outputs", ["index", "confidence"]) for k in self.names}
        self.values = {k: config["questions"][k].get("values") for k in self.names}
        self.slots = self._slot_names()
        self.state_key = config.get("state_key", "pilot")
        self.B = len(self.qs)


# ─────────────────────────────────────────────
#  opendecider-small (Qwen3-4B + LoRA), FP8 + CUDA Graph
# ─────────────────────────────────────────────
class SmallDecider(_Numbers):
    """Forward all B questions of one set at once as a single right-padded batch (causal, so padding does not affect answers).
    Input length is snapped to the --small-buckets buckets, and the decoder forward of each bucket is captured as a CUDA Graph.
    The sets share one graph memory pool (safe because requests are handled one at a time)."""

    def __init__(self, config: dict, model, buckets: list[int], use_graph: bool, pool=None):
        import json as _json

        import torch
        from opendecider import OpenDecider
        from opendecider.prompt import LETTERS, SYSTEM, _SLOT, render, text_ids

        self.torch, self.m, self._json = torch, model, _json
        self._render, self._text_ids = render, text_ids
        self._load_questions(config, OpenDecider.prepare)
        for k, o in zip(self.names, self.opts):
            if len(o) > len(LETTERS):
                raise SystemExit(f"question {k!r}: {len(o)} options, the FP8 server reads letters only (max 26)")
        tok = model.tok
        s = tok.apply_chat_template([{"role": "system", "content": SYSTEM}, {"role": "user", "content": _SLOT}],
                                    add_generation_prompt=True, tokenize=False, enable_thinking=False)
        head, _, tail = s.partition(_SLOT)
        self.head = tok.encode(head, add_special_tokens=False)
        self.tail = tok.encode(tail, add_special_tokens=False)
        self.pad_id = tok.pad_token_id if tok.pad_token_id is not None else 0
        self.n_opts = [len(o) for o in self.opts]
        self.k = max(self.n_opts)   # softmax over each question's own option letters only
        self.mask = torch.full((self.B, self.k), float("-inf"), device=model.device)
        for i, n in enumerate(self.n_opts):
            self.mask[i, :n] = 0.0
        # _scaled_mm: the row count (B×L) must be a multiple of 16 -> round bucket lengths up to multiples of 16
        self.buckets = sorted({(b + 15) // 16 * 16 for b in buckets})
        self.max_len = self.buckets[-1]
        fixed = max(len(r) for r in self._rows(""))
        if fixed + 8 > self.max_len:
            raise SystemExit(f"questions/options alone take {fixed} tokens -> raise the --small-buckets maximum ({self.max_len})")
        self.use_graph = use_graph and model.device == "cuda"
        self.pool = pool
        self.graphs: dict[int, tuple] = {}
        if self.use_graph:
            if self.pool is None:
                self.pool = torch.cuda.graph_pool_handle()
            for L in self.buckets:
                self.graphs[L] = self._capture(L)

    def _state_text(self, state) -> str:
        return state if isinstance(state, str) else self._json.dumps(state, indent=1, ensure_ascii=False)

    def _rows(self, st: str) -> list[list[int]]:
        return [self.head + self._text_ids(self.m.tok, self._render(st, q["instructions"], o)) + self.tail
                for q, o in zip(self.qs.values(), self.opts)]

    def _capture(self, L: int):
        torch = self.torch
        x = torch.full((self.B, L), self.pad_id, dtype=torch.long, device="cuda")
        with torch.inference_mode():
            s = torch.cuda.Stream()
            s.wait_stream(torch.cuda.current_stream())
            with torch.cuda.stream(s):
                for _ in range(3):
                    self.m.forward_hidden(x)
            torch.cuda.current_stream().wait_stream(s)
            g = torch.cuda.CUDAGraph()
            with torch.cuda.graph(g, pool=self.pool):
                h = self.m.forward_hidden(x)
        return g, x, h

    def warm(self) -> None:
        if self.use_graph:
            self.graphs[self.buckets[0]][0].replay()
            self.torch.cuda.synchronize()

    def infer(self, state) -> tuple[list[dict], int]:
        torch = self.torch
        st = self._state_text(state)
        rows = self._rows(st)
        need = max(len(r) for r in rows)
        if need > self.max_len:   # truncate the state sentence to fit (questions/options are kept)
            st_ids = self._text_ids(self.m.tok, st)
            keep = max(len(st_ids) - (need - self.max_len) - 2, 0)
            st = self.m.tok.decode(st_ids[:keep])
            rows = self._rows(st)
            need = max(len(r) for r in rows)
        L = next(b for b in self.buckets if b >= need)
        xs = torch.full((self.B, L), self.pad_id, dtype=torch.long)
        for i, r in enumerate(rows):
            xs[i, :len(r)] = torch.tensor(r)
        last = torch.tensor([len(r) - 1 for r in rows])
        with torch.inference_mode():
            if self.use_graph:
                g, x, h = self.graphs[L]
                x.copy_(xs, non_blocking=True)
                g.replay()
            else:
                h = self.m.forward_hidden(xs.to(self.m.device))
            hl = h[torch.arange(self.B, device=h.device), last.to(h.device)]
            logits = self.m.letter_logits(hl)
            probs = torch.softmax(logits[:, :self.k] + self.mask, -1).cpu().tolist()   # one GPU -> CPU copy
        return [dict(zip(o, p[:len(o)])) for o, p in zip(self.opts, probs)], L


# ─────────────────────────────────────────────
#  opendecider-nano (encoder) + CUDA Graph
# ─────────────────────────────────────────────
class FlightDecider(_Numbers):
    def __init__(self, config: dict, model_name: str, device: str, dtype: str,
                 buckets: list[int], use_graph: bool, model=None):
        import torch
        from opendecider import load
        from opendecider.questions import options

        self.torch = torch
        # several question sets share one model (one copy in VRAM)
        self.model = model if model is not None else load(model_name, device=device, dtype=dtype)
        self.state_key = config.get("state_key", "pilot")
        self.impl = self.model.impl
        if not hasattr(self.impl, "enc"):
            raise SystemExit("This server path is for opendecider-nano (encoder) models.")
        self.device = device
        raw_q = {k: {kk: vv for kk, vv in v.items() if kk not in ("outputs", "values")}
                 for k, v in config["questions"].items()}
        self.qs = self.model.prepare(raw_q)
        self.names = list(self.qs)
        self.opts = [options(q) for q in self.qs.values()]
        self.outputs = {k: config["questions"][k].get("outputs", ["index", "confidence"]) for k in self.names}
        self.values = {k: config["questions"][k].get("values") for k in self.names}
        self.slots = self._slot_names()

        tok = self.impl.tok
        self.pad_id, self.mask_id = tok.pad_token_id, tok.mask_token_id
        self.B = len(self.qs)
        self.buckets = sorted(buckets)
        self.max_len = self.buckets[-1]
        # token count of the question/option part alone -> how much room is left for the state
        fixed = max(len(self._ids_for("")[i]) for i in range(self.B))
        if fixed + 8 > self.max_len:
            raise SystemExit(f"questions/options alone take {fixed} tokens -> raise the --buckets maximum ({self.max_len})")

        self.graphs: dict[int, tuple] = {}
        self.use_graph = use_graph and device == "cuda"
        if self.use_graph:
            for L in self.buckets:
                self.graphs[L] = self._capture(L)

    # one state -> token ids per question (a long state is truncated on the state side to fit max_len)
    def _ids_for(self, state) -> list[list[int]]:
        from opendecider.prompt import nano_ids
        return [nano_ids(self.impl.tok, state, q["instructions"], o, self.max_len)[0]
                for q, o in zip(self.qs.values(), self.opts)]

    def _capture(self, L: int):
        torch = self.torch
        x = torch.full((self.B, L), self.pad_id, dtype=torch.long, device="cuda")
        a = torch.zeros((self.B, L), dtype=torch.long, device="cuda")
        a[:, :8] = 1
        enc = self.impl.enc
        with torch.inference_mode():
            s = torch.cuda.Stream()
            s.wait_stream(torch.cuda.current_stream())
            with torch.cuda.stream(s):
                for _ in range(3):
                    enc(input_ids=x, attention_mask=a)
            torch.cuda.current_stream().wait_stream(s)
            g = torch.cuda.CUDAGraph()
            with torch.cuda.graph(g):
                h = enc(input_ids=x, attention_mask=a).last_hidden_state
        return g, x, a, h

    def warm(self) -> None:
        if self.use_graph:
            self.graphs[self.buckets[0]][0].replay()
            self.torch.cuda.synchronize()

    def infer(self, state) -> tuple[list[dict], int]:
        """-> (per-question {option: prob}, bucket length used)"""
        torch = self.torch
        ids = self._ids_for(state)
        need = max(len(r) for r in ids)
        L = next(b for b in self.buckets if b >= need)
        with torch.inference_mode():
            if self.use_graph:
                g, x, a, h = self.graphs[L]
                xs = torch.full((self.B, L), self.pad_id, dtype=torch.long)
                as_ = torch.zeros((self.B, L), dtype=torch.long)
                for i, r in enumerate(ids):
                    xs[i, :len(r)] = torch.tensor(r)
                    as_[i, :len(r)] = 1
                x.copy_(xs)
                a.copy_(as_)
                g.replay()
                hidden = h
            else:
                xs = torch.full((self.B, L), self.pad_id, dtype=torch.long)
                as_ = torch.zeros((self.B, L), dtype=torch.long)
                for i, r in enumerate(ids):
                    xs[i, :len(r)] = torch.tensor(r)
                    as_[i, :len(r)] = 1
                hidden = self.impl.enc(input_ids=xs.to(self.device), attention_mask=as_.to(self.device)).last_hidden_state
            # gather only the hidden states at the option marker ([MASK]) positions and run the head once
            rows, cols, sizes = [], [], []
            for i, r in enumerate(ids):
                pos = [j for j, t in enumerate(r) if t == self.mask_id]
                if len(pos) != len(self.opts[i]):
                    raise RuntimeError(f"question {self.names[i]!r}: expected {len(self.opts[i])} markers, got {len(pos)}")
                rows += [i] * len(pos)
                cols += pos
                sizes.append(len(pos))
            sel = hidden[torch.tensor(rows, device=hidden.device), torch.tensor(cols, device=hidden.device)]
            logits = self.impl.head(sel).squeeze(-1).float()
            probs_all = []
            for chunk in torch.split(logits, sizes):
                probs_all.append(torch.softmax(chunk, -1))
            flat = torch.cat(probs_all).tolist()   # one GPU -> CPU copy
        out, k = [], 0
        for i, n in enumerate(sizes):
            out.append(dict(zip(self.opts[i], flat[k:k + n])))
            k += n
        return out, L


# ─────────────────────────────────────────────
#  UDP server
# ─────────────────────────────────────────────
def model_kind(name: str) -> str:
    """kind from opendecider.json ("nano" / "small")"""
    p = Path(name).expanduser()
    if not (p / "opendecider.json").exists():
        from huggingface_hub import snapshot_download
        p = Path(snapshot_download(name))
    return json.loads((p / "opendecider.json").read_text())["kind"]


def make_state(req: dict, key: str = "pilot"):
    text = req.get("text", "")
    state = req.get("state")
    if isinstance(state, dict):
        return {key: text, **state} if text else state
    if state is not None:
        return {key: text, "state": state}
    return {key: text}


def load_set_specs(args: argparse.Namespace) -> list[tuple[str, dict]]:
    """[(set name, question config)] - the first one is the keep-warm target"""
    specs = []
    if args.config:
        specs.append(("pilot", json.loads(Path(args.config).read_text(encoding="utf-8"))))
    for spec in [x for x in args.sets.split(",") if "=" in x]:
        name, path = spec.split("=", 1)
        if not Path(path).exists():
            print(f"[decider] question set {name!r}: file not found: {path} (skipped)")
            continue
        specs.append((name.strip(), json.loads(Path(path).read_text(encoding="utf-8"))))
    if not specs:
        raise SystemExit("no question sets at all (check --sets / --config)")
    return specs


def model_for(args: argparse.Namespace, specs: list[tuple[str, dict]]) -> str:
    return args.model or next((c["model"] for _, c in specs if c.get("model")), DEFAULT_MODEL)


def serve(args: argparse.Namespace) -> None:
    specs = load_set_specs(args)
    device = "cpu" if args.gpu == "cpu" else "cuda"
    model_name = model_for(args, specs)

    import torch
    torch.set_num_threads(max(1, args.threads))
    if device == "cuda" and not torch.cuda.is_available():
        raise SystemExit("no CUDA GPU found (check --gpu or the driver)")
    t0 = time.perf_counter()
    kind = model_kind(model_name)
    (first_name, cfg), extra = specs[0], specs[1:]
    if kind == "small":
        from small_fp8 import SmallFp8
        if device != "cuda" and args.quant == "fp8":
            raise SystemExit("fp8 requires a CUDA GPU (sm_89 or newer)")
        m = SmallFp8(model_name, device=device, quant=args.quant, weight_scale=args.weight_scale)
        buckets = [int(b) for b in args.small_buckets.split(",") if b.strip()]
        dec = SmallDecider(cfg, m, buckets, not args.no_graph)
        sets = {first_name: (dec, cfg)}
        for name, c in extra:
            sets[name] = (SmallDecider(c, m, buckets, not args.no_graph, pool=dec.pool), c)
        prec = f"{args.quant}/{m.weight_scale}, weights {m.vram_gb():.2f} GB"
        if device == "cuda":
            prec += f", VRAM in use {torch.cuda.memory_reserved() / 2**30:.2f} GB"
    else:
        buckets = [int(b) for b in args.buckets.split(",") if b.strip()]
        dec = FlightDecider(cfg, model_name, device, args.dtype, buckets, not args.no_graph)
        sets = {first_name: (dec, cfg)}
        for name, c in extra:
            sets[name] = (FlightDecider(c, model_name, device, args.dtype, buckets, not args.no_graph,
                                        model=dec.model), c)
        prec = args.dtype
    gpu_name = torch.cuda.get_device_name(0) if device == "cuda" else "CPU"
    print(f"[decider] {model_name} on {gpu_name} ({prec}), CUDA Graph {'ON ' + str(dec.buckets) if dec.use_graph else 'OFF'}, "
          f"ready in {time.perf_counter() - t0:.1f}s")
    for name, (d, _) in sets.items():
        print(f"[decider] set {name!r}: {d.B} questions, slots {', '.join(d.slots)}")

    # warm-up
    for d, _ in sets.values():
        for _ in range(3):
            d.infer({d.state_key: "turn left"})

    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    if os.name == "nt" and hasattr(socket, "SIO_UDP_CONNRESET"):
        sock.ioctl(socket.SIO_UDP_CONNRESET, False)  # keep recvfrom from raising when a client goes away
    sock.bind((args.host, args.port))
    sock.settimeout(args.keepwarm_ms / 1000.0 if args.keepwarm_ms > 0 else None)
    print(f"[decider] listening on UDP {args.host}:{args.port} (Ctrl+C to quit)")

    log = open(args.log, "a", encoding="utf-8") if args.log else None
    if log and log.tell() == 0:
        log.write("time,id,bucket,latency_ms,text," + ",".join(dec.slots) + "\n")

    while True:
        try:
            data, addr = sock.recvfrom(65535)
        except socket.timeout:
            if kind == "small":
                dec.warm()
            else:
                for d, _ in sets.values():
                    d.warm()
            continue
        except KeyboardInterrupt:
            break
        t_start = time.perf_counter()
        rid = 0
        try:
            req = json.loads(data.decode("utf-8"))
            rid = int(req.get("id", 0)) & 0xFFFFFFFF
            cmd = req.get("cmd")
            if cmd == "ping":
                sock.sendto(json.dumps({"ok": True}).encode(), addr)
                continue
            set_name = req.get("set", "pilot")
            if set_name not in sets:
                raise ValueError(f"unknown question set {set_name!r} (have {list(sets)})")
            d, c = sets[set_name]
            if cmd == "schema":
                sock.sendto(json.dumps({"set": set_name, "slots": d.slots, "buckets": d.buckets, "model": model_name,
                                        "questions": c["questions"]}, ensure_ascii=False).encode("utf-8"), addr)
                continue
            probs, L = d.infer(make_state(req, d.state_key))
            dec_used = d
            nums, summary = dec_used.to_numbers(probs)
            ms = (time.perf_counter() - t_start) * 1000.0
            if req.get("reply") == "json":
                body = {"id": rid, "status": OK, "latency_ms": round(ms, 2), "bucket": L,
                        "numbers": [round(v, 4) for v in nums], "slots": dec_used.slots, "answers": summary}
                sock.sendto(json.dumps(body, ensure_ascii=False).encode("utf-8"), addr)
            else:
                sock.sendto(HEADER.pack(MAGIC, rid, OK, 0, len(nums), ms) + struct.pack(f"<{len(nums)}f", *nums), addr)
            if not args.quiet:
                print(f"[{rid}] {set_name} {ms:5.1f}ms L={L:3} | {req.get('text', '')[:60]!r} → {summary}")
            if log:
                log.write(f"{time.time():.3f},{rid},{L},{ms:.2f},{json.dumps(req.get('text', ''), ensure_ascii=False)},"
                          + ",".join(f"{v:.4f}" for v in nums) + "\n")
                log.flush()
        except (ValueError, KeyError, TypeError) as e:
            sock.sendto(HEADER.pack(MAGIC, rid, BAD_REQUEST, 0, 0, 0.0), addr)
            print(f"[decider] bad request {addr}: {e}", file=sys.stderr)
        except Exception as e:  # noqa: BLE001 - the server must not die
            sock.sendto(HEADER.pack(MAGIC, rid, INTERNAL_ERROR, 0, 0, 0.0), addr)
            print(f"[decider] internal error: {type(e).__name__}: {e}", file=sys.stderr)


def main() -> None:
    args = parse_args()
    if hasattr(sys.stdout, "reconfigure"):   # line-by-line output even when redirected to a file/pipe
        sys.stdout.reconfigure(line_buffering=True)
    # select the GPU before importing torch (same PCI order numbering as nvidia-smi)
    if args.gpu != "cpu":
        os.environ["CUDA_DEVICE_ORDER"] = "PCI_BUS_ID"
        os.environ["CUDA_VISIBLE_DEVICES"] = str(args.gpu)
    hub = Path.home() / ".cache/huggingface/hub"
    if args.all_sets:
        args.config = str(HERE / "flight_questions.json")
        args.sets = f"tactical={HERE / 'tactical_questions.json'},priority={HERE / 'priority_questions.json'}"
    cfg_model = model_for(args, load_set_specs(args))
    need = [cfg_model] + (["Qwen/Qwen3-4B-Instruct-2507"] if "small" in cfg_model else [])
    cached = all(Path(n).exists() or (hub / ("models--" + n.replace("/", "--"))).exists() for n in need)
    os.environ.setdefault("HF_HUB_OFFLINE", "1" if cached else "0")
    print(f"[decider] {pin_process(parse_cpus(args.cpus))}")
    serve(args)


if __name__ == "__main__":
    main()
