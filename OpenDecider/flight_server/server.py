"""OpenDecider 비행 명령 서버 (UDP, 저지연)

게임이 보낸 영어 문장(+선택적 상태)에 대해, 미리 정한 질문 세트의 OpenDecider 답을 **숫자 배열**로 돌려준다.
역할 분담: NIL = 전술 판단(tactical: 미사일 회피 여부)만. 자연어 명령 · 적 우선순위는 LLM 담당.
(요청을 하나씩 처리하므로, 다른 세트가 섞이면 small FP8(세트당 50~100 ms)에서 tactical 응답이 밀림)

  python server.py                         # 기본: tactical 세트만, opendecider-small FP8, DECISION_BASE_URL (127.0.0.1:4300), DECISION_GPU, DECISION_CPUS
  python server.py --all-sets              # 예전 구성 (pilot + tactical + priority, Godot 기준판 NIL 콘솔용)
  python server.py --model manjunathshiva/opendecider-nano --all-sets   # 예전 nano 서버 그대로

지연을 줄이는 방법
  - 질문 세트가 고정이므로 입력 길이를 몇 개 구간(--buckets)으로 고정하고, 구간마다 인코더 forward를
    CUDA Graph로 미리 캡처해 둔다 → 커널 실행 오버헤드(작은 배치에서 ~10ms)가 사라지고 지연이 일정해짐.
  - 상태 문장이 가장 큰 구간보다 길면 상태 쪽을 잘라 맞춤(선택지는 항상 보존).
  - 대기 중에는 --keepwarm-ms(기본 100ms) 간격으로 가장 작은 그래프를 재생해 GPU가 절전으로 내려가지 않게 함
    (5060 실측: 0.4초 이상 쉬면 다음 요청이 +70ms. 100ms 예열이면 GPU 사용률 ~4%로 제거됨).
  - 프로세스를 지정 GPU(CUDA_VISIBLE_DEVICES)와 CPU 코어(affinity), 높은 우선순위로 고정.

──────────────── UDP 프로토콜 (리틀 엔디안) ────────────────
요청: UTF-8 JSON 한 데이터그램
  {"id": 7, "text": "break left, missile inbound", "state": {"alt_m": 320, "speed_mps": 85}}
     id     : u32 범위 정수, 응답에 그대로 돌아옴
     text   : 조종사 명령 (영어 권장 — 모델이 영어 전용)
     state  : (선택) 모델에 같이 보여 줄 상황 정보
     reply  : (선택) "json"이면 사람이 읽는 JSON으로 응답 (디버그용)
     set    : (선택) 질문 세트 이름. 기본 "pilot"(조종사 자연어 명령, flight_questions.json)
              "tactical" = 위협 상황 판단 (tactical_questions.json) — 게임이 상황 문장을 만들어 보냄
              "priority" = 적 처리 우선순위 (priority_questions.json) — 보이는 적마다 문장 하나씩
  {"cmd": "schema", "set": "tactical"}  → JSON: 그 세트의 숫자 슬롯 이름/순서, 질문 (set 생략 시 pilot)
  {"cmd": "ping"}    → JSON: {"ok": true}

응답 (기본, 바이너리):
  header  '<4sIBBHf'  = magic b"ODR1", id u32, status u8 (0 OK, 1 잘못된 요청, 2 내부 오류),
                        reserved u8, n u16 (숫자 개수), latency_ms f32 (서버 내부 처리 시간)
  body    n × float32 — 슬롯 순서는 {"cmd": "schema"}로 확인 (질문 순서 × 각 질문의 outputs 순서)

outputs 종류
  index       choice/score: 가장 확률 높은 선택지의 번호 (criteria 순서, 0부터)
  confidence  그 선택지의 확률
  expected    score: 단계 번호의 기대값 (확률 가중 평균)
  value       score: values 표를 확률로 가중 평균한 값 (예: 각도)
  prob        noul: "예" 확률
  p:<option>  해당 선택지의 확률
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
                   help='"pilot" 세트(자연어 명령) 질문 파일. 기본: 없음 — 자연어 명령 · 적 우선순위는 LLM 담당, '
                        'NIL은 tactical만 (요청이 한 줄로 처리되므로 다른 세트가 tactical 응답을 늦추지 않게)')
    p.add_argument("--sets", default="tactical=" + str(HERE / "tactical_questions.json"),
                   help="질문 세트: 이름=파일[,이름=파일...] (모델은 하나를 공유, 세트마다 CUDA Graph)")
    p.add_argument("--all-sets", action="store_true",
                   help="예전 구성: pilot(flight_questions.json) + tactical + priority (Godot 기준판의 NIL 콘솔 · 우선순위용)")
    host, port = _decision_host_port()
    p.add_argument("--model", default=os.environ.get("DECISION_MODEL") or None,
                   help="model name/path (default: DECISION_MODEL, else the question file's model)")
    p.add_argument("--host", default=host, help="bind address (default: host of DECISION_BASE_URL)")
    p.add_argument("--port", type=int, default=port, help="UDP port (default: port of DECISION_BASE_URL)")
    p.add_argument("--gpu", default=os.environ.get("DECISION_GPU", "0"),
                   help="GPU index (nvidia-smi / PCI order), 'cpu' = run on CPU (default: DECISION_GPU or 0)")
    p.add_argument("--cpus", default=os.environ.get("DECISION_CPUS", ""),
                   help="logical CPUs to pin, e.g. 20-23 or 20,21; empty = no pinning (default: DECISION_CPUS)")
    p.add_argument("--threads", type=int, default=2, help="PyTorch CPU 스레드 수")
    p.add_argument("--dtype", default="bfloat16", choices=["bfloat16", "float32"], help="nano 전용")
    p.add_argument("--buckets", default="64,96,128,192", help="nano: 입력 길이 구간 (토큰). 구간마다 CUDA Graph 하나")
    p.add_argument("--quant", default="fp8", choices=["fp8", "bf16"],
                   help="small 전용: fp8 = e4m3 가중치(채널별 스케일)+동적 활성값, FP8 텐서 코어 (5060 8 GB에 맞음). "
                        "bf16 = 기준(비교용, ~8 GB라 5060에는 안 들어감)")
    p.add_argument("--weight-scale", default="tensor", choices=["tensor", "channel"],
                   help="fp8 가중치 스케일: tensor = _scaled_mm에 합침(빠름), channel = 출력 채널별(출력에 곱 한 번 더)")
    p.add_argument("--small-buckets", default="160,224,288,384",
                   help="small: 입력 길이 구간 (토큰, 16의 배수로 올림). 프롬프트가 chat 템플릿+선택지 목록이라 nano보다 김")
    p.add_argument("--no-graph", action="store_true", help="CUDA Graph 끄기 (디버그/비교용)")
    p.add_argument("--keepwarm-ms", type=float, default=100.0,
                   help="유휴 시 GPU 예열 간격. 0이면 끔. 0.4초 이상 쉬면 5060이 절전으로 내려가 첫 요청이 ~70ms 더 걸림")
    p.add_argument("--log", default="", help="요청별 CSV 로그 파일 경로 (빈 값이면 끔)")
    p.add_argument("--quiet", action="store_true", help="요청마다 콘솔 출력하지 않음")
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")  # Korean help text on cp1252 consoles
    return p.parse_args()


# ─────────────────────────────────────────────
#  프로세스 고정 (torch import 전에)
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
    """CPU affinity + 높은 우선순위. 실패해도 서버는 계속 동작."""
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
            msgs.append(f"affinity 실패({e})")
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
        msgs.append(f"priority 실패({e})")
    return ", ".join(msgs)


# ─────────────────────────────────────────────
#  공통: 질문별 확률 → 슬롯 숫자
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
        """질문별 확률 → 슬롯 숫자 배열 + 사람이 읽는 요약"""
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
    """한 세트의 질문 B개를 오른쪽 패딩 배치 하나로 한 번에 forward (causal이라 패딩이 답에 영향 없음).
    입력 길이는 --small-buckets 구간으로 고정하고 구간마다 디코더 forward를 CUDA Graph로 캡처.
    세트들은 그래프 메모리 풀을 공유(요청은 하나씩 처리하므로 안전)."""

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
        self.k = max(self.n_opts)   # 질문마다 자기 선택지 글자만 softmax
        self.mask = torch.full((self.B, self.k), float("-inf"), device=model.device)
        for i, n in enumerate(self.n_opts):
            self.mask[i, :n] = 0.0
        # _scaled_mm: 행 수(B×L)가 16의 배수여야 함 → 구간 길이를 16의 배수로
        self.buckets = sorted({(b + 15) // 16 * 16 for b in buckets})
        self.max_len = self.buckets[-1]
        fixed = max(len(r) for r in self._rows(""))
        if fixed + 8 > self.max_len:
            raise SystemExit(f"질문/선택지만 {fixed} 토큰 → --small-buckets 최대값({self.max_len})을 늘리세요")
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
        if need > self.max_len:   # 상태 문장을 잘라 맞춤 (질문/선택지는 보존)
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
            probs = torch.softmax(logits[:, :self.k] + self.mask, -1).cpu().tolist()   # GPU → CPU 한 번
        return [dict(zip(o, p[:len(o)])) for o, p in zip(self.opts, probs)], L


# ─────────────────────────────────────────────
#  opendecider-nano (인코더) + CUDA Graph
# ─────────────────────────────────────────────
class FlightDecider(_Numbers):
    def __init__(self, config: dict, model_name: str, device: str, dtype: str,
                 buckets: list[int], use_graph: bool, model=None):
        import torch
        from opendecider import load
        from opendecider.questions import options

        self.torch = torch
        # 여러 질문 세트가 모델 하나를 공유 (VRAM 1벌)
        self.model = model if model is not None else load(model_name, device=device, dtype=dtype)
        self.state_key = config.get("state_key", "pilot")
        self.impl = self.model.impl
        if not hasattr(self.impl, "enc"):
            raise SystemExit("이 서버는 opendecider-nano 계열(인코더) 모델용입니다.")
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
        # 질문/선택지 부분만의 토큰 수 → 상태에 남는 자리 확인용
        fixed = max(len(self._ids_for("")[i]) for i in range(self.B))
        if fixed + 8 > self.max_len:
            raise SystemExit(f"질문/선택지만 {fixed} 토큰 → --buckets 최대값({self.max_len})을 늘리세요")

        self.graphs: dict[int, tuple] = {}
        self.use_graph = use_graph and device == "cuda"
        if self.use_graph:
            for L in self.buckets:
                self.graphs[L] = self._capture(L)

    # 상태 하나 → 질문별 토큰 id (상태가 길면 max_len에 맞게 상태 쪽을 자름)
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
        """→ (질문별 {option: prob}, 사용한 구간 길이)"""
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
            # 선택지 마커([MASK]) 위치의 은닉 상태만 모아 헤드 한 번에 통과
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
            flat = torch.cat(probs_all).tolist()   # GPU → CPU 한 번
        out, k = [], 0
        for i, n in enumerate(sizes):
            out.append(dict(zip(self.opts[i], flat[k:k + n])))
            k += n
        return out, L


# ─────────────────────────────────────────────
#  UDP 서버
# ─────────────────────────────────────────────
def model_kind(name: str) -> str:
    """opendecider.json의 kind ("nano" / "small")"""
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
    """[(세트 이름, 질문 설정)] — 첫 번째가 keep-warm 대상"""
    specs = []
    if args.config:
        specs.append(("pilot", json.loads(Path(args.config).read_text(encoding="utf-8"))))
    for spec in [x for x in args.sets.split(",") if "=" in x]:
        name, path = spec.split("=", 1)
        if not Path(path).exists():
            print(f"[decider] 질문 세트 {name!r} 파일 없음: {path} (건너뜀)")
            continue
        specs.append((name.strip(), json.loads(Path(path).read_text(encoding="utf-8"))))
    if not specs:
        raise SystemExit("질문 세트가 하나도 없음 (--sets / --config 확인)")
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
        raise SystemExit("CUDA GPU를 찾지 못함 (--gpu 번호 또는 드라이버 확인)")
    t0 = time.perf_counter()
    kind = model_kind(model_name)
    (first_name, cfg), extra = specs[0], specs[1:]
    if kind == "small":
        from small_fp8 import SmallFp8
        if device != "cuda" and args.quant == "fp8":
            raise SystemExit("fp8은 CUDA GPU(sm_89 이상) 전용")
        m = SmallFp8(model_name, device=device, quant=args.quant, weight_scale=args.weight_scale)
        buckets = [int(b) for b in args.small_buckets.split(",") if b.strip()]
        dec = SmallDecider(cfg, m, buckets, not args.no_graph)
        sets = {first_name: (dec, cfg)}
        for name, c in extra:
            sets[name] = (SmallDecider(c, m, buckets, not args.no_graph, pool=dec.pool), c)
        prec = f"{args.quant}/{m.weight_scale}, 가중치 {m.vram_gb():.2f} GB"
        if device == "cuda":
            prec += f", VRAM 사용 {torch.cuda.memory_reserved() / 2**30:.2f} GB"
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
          f"준비 {time.perf_counter() - t0:.1f}s")
    for name, (d, _) in sets.items():
        print(f"[decider] 세트 {name!r}: 질문 {d.B}개, 슬롯 {', '.join(d.slots)}")

    # 예열
    for d, _ in sets.values():
        for _ in range(3):
            d.infer({d.state_key: "turn left"})

    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    if os.name == "nt" and hasattr(socket, "SIO_UDP_CONNRESET"):
        sock.ioctl(socket.SIO_UDP_CONNRESET, False)  # 클라이언트가 닫혀도 recvfrom이 예외를 내지 않게
    sock.bind((args.host, args.port))
    sock.settimeout(args.keepwarm_ms / 1000.0 if args.keepwarm_ms > 0 else None)
    print(f"[decider] UDP {args.host}:{args.port} 대기 중 (Ctrl+C 종료)")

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
            print(f"[decider] 잘못된 요청 {addr}: {e}", file=sys.stderr)
        except Exception as e:  # noqa: BLE001 — 서버는 죽지 않음
            sock.sendto(HEADER.pack(MAGIC, rid, INTERNAL_ERROR, 0, 0, 0.0), addr)
            print(f"[decider] 내부 오류: {type(e).__name__}: {e}", file=sys.stderr)


def main() -> None:
    args = parse_args()
    if hasattr(sys.stdout, "reconfigure"):   # 파일/파이프로 보내도 줄마다 바로 보이게
        sys.stdout.reconfigure(line_buffering=True)
    # torch를 import하기 전에 GPU 선택 (nvidia-smi와 같은 PCI 순서 번호)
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
