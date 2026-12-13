"""opendecider-small: FP8 server path validation (accuracy · latency)

  # 1) reference: the package's exact path (bf16, one question at a time) — needs ~9 GB VRAM → GPU 0 (4080 SUPER)
  python eval_small.py run --mode reference --gpu 0 --out ref.json
  # 2) server path (batched per set + CUDA Graph), FP8 on GPU 1 (5060)
  python eval_small.py run --mode server --quant fp8 --gpu 1 --out fp8.json
  # 3) compare: top-answer agreement, probability difference, agreement on the game threshold (evade 0.55)
  python eval_small.py compare ref.json fp8.json

Cases use exactly the sentence format the game (Unity ThreatAdvisor / TargetPriority) actually produces.
"""
from __future__ import annotations

import argparse
import json
import os
import statistics
import sys
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent

PILOT = [
    "Break left now, missile inbound!", "turn right ninety degrees", "climb, take it easy", "do a barrel roll",
    "full throttle, afterburner", "reverse course", "level off", "engage the target", "what's our fuel status?",
    "break right hard", "slow down a little and descend", "come left fifteen", "dive, dive, dive!",
    "go up and boost", "hold steady", "attack that drone at two o'clock",
]


def tactical_cases() -> list[str]:
    out = []
    for ttc, dist in [(30.0, 2400), (12.0, 1100), (7.0, 650), (4.0, 380), (2.5, 230), (1.2, 110), (0.6, 55)]:
        words = ("far away, no danger yet" if ttc > 15 else "approaching, a few seconds left" if ttc > 5
                 else "close, about to hit" if ttc > 1.5 else "right on us, impact imminent")
        for clock, elev, extra in [(6, "level", ""), (2, "slightly high", " 2 missiles tracking us."),
                                   (9, "slightly low", " Altitude 140 m. Hull 35%. The pilot has not reacted to the "
                                                       "warning (no evasive input for 1.6 s since missile warning).")]:
            out.append(f"Missile inbound from {clock} o'clock, {elev}, {words} ({dist} m, impact in {ttc:.1f} s)."
                       + extra)
    return out


PRIORITY = [
    "Missile launcher at 12 o'clock, level, far away (1800 m), holding position. It is outside its missile range.",
    "Missile launcher at 2 o'clock, slightly high, in range (700 m), holding position. It is inside its missile range "
    "and aiming at us. It has 2 missiles flying at us.",
    "Small attack drone at 11 o'clock, level, close (90 m), closing fast. It has no weapons but can ram us.",
    "Small attack drone at 6 o'clock, slightly low, very close (40 m), closing fast. It is right next to us and can "
    "ram us.",
    "Small attack drone at 3 o'clock, level, far away (1500 m), moving away. It has no weapons but can ram us.",
    "Missile launcher at 8 o'clock, level, medium range (1100 m), holding position. It is inside its missile range "
    "and aiming at us.",
]


def load_sets() -> dict[str, dict]:
    sets = {}
    for name, f in [("pilot", "flight_questions.json"), ("tactical", "tactical_questions.json"),
                    ("priority", "priority_questions.json")]:
        sets[name] = json.loads((HERE / f).read_text(encoding="utf-8"))
    return sets


def cases() -> list[tuple[str, str]]:
    return ([("pilot", t) for t in PILOT] + [("tactical", t) for t in tactical_cases()]
            + [("priority", t) for t in PRIORITY])


def run(a: argparse.Namespace) -> None:
    os.environ["CUDA_DEVICE_ORDER"] = "PCI_BUS_ID"
    os.environ["CUDA_VISIBLE_DEVICES"] = str(a.gpu)
    os.environ.setdefault("HF_HUB_OFFLINE", "1")
    sys.path.insert(0, str(HERE))
    import torch
    from server import SmallDecider, make_state

    sets = load_sets()
    t0 = time.perf_counter()
    if a.mode == "reference":
        from opendecider import load
        model = load(a.model, device="cuda")
        runners = {}
        for name, cfg in sets.items():
            qs = model.prepare({k: {kk: vv for kk, vv in v.items() if kk not in ("outputs", "values")}
                                for k, v in cfg["questions"].items()})
            sk = cfg.get("state_key", "pilot")
            runners[name] = (lambda text, qs=qs, sk=sk: model.decide(model.items(make_state({"text": text}, sk), qs))[0],
                             list(qs))
        desc = "reference bf16 (opendecider.load, one question per pass)"
    else:
        from small_fp8 import SmallFp8
        m = SmallFp8(a.model, device="cuda", quant=a.quant, weight_scale=a.weight_scale)
        buckets = [int(b) for b in a.buckets.split(",")]
        runners, pool = {}, None
        for name, cfg in sets.items():
            d = SmallDecider(cfg, m, buckets, not a.no_graph, pool=pool)
            pool = d.pool
            runners[name] = (lambda text, d=d: d.infer(make_state({"text": text}, d.state_key))[0], d.names)
        desc = f"server {a.quant}/{m.weight_scale} (batched per set, CUDA Graph {'off' if a.no_graph else 'on'})"
    load_s = time.perf_counter() - t0
    gpu = torch.cuda.get_device_name(0)
    print(f"[eval] {desc} on {gpu}, load {load_s:.1f}s, VRAM reserved {torch.cuda.memory_reserved() / 2**30:.2f} GB")

    results, lat = [], {k: [] for k in sets}
    for s, text in cases():
        fn, names = runners[s]
        for _ in range(2):
            fn(text)   # warm
        times = []
        for _ in range(a.repeat):
            torch.cuda.synchronize()
            t = time.perf_counter()
            probs = fn(text)
            torch.cuda.synchronize()
            times.append((time.perf_counter() - t) * 1000)
        lat[s].append(statistics.median(times))
        results.append({"set": s, "text": text, "probs": dict(zip(names, probs)), "ms": statistics.median(times)})
    for s, v in lat.items():
        print(f"[eval]   {s:9}: median {statistics.median(v):6.1f} ms  max {max(v):6.1f} ms  ({len(v)} cases)")
    Path(a.out).write_text(json.dumps({"desc": desc, "gpu": gpu, "results": results}, indent=1), encoding="utf-8")
    print(f"[eval] -> {a.out}")


def compare(a: argparse.Namespace) -> None:
    ref = json.loads(Path(a.ref).read_text(encoding="utf-8"))
    new = json.loads(Path(a.new).read_text(encoding="utf-8"))
    print(f"ref: {ref['desc']} ({ref['gpu']})\nnew: {new['desc']} ({new['gpu']})\n")
    agree = total = 0
    max_d, diffs = 0.0, []
    flips = []
    per_q: dict[str, list] = {}
    for r, n in zip(ref["results"], new["results"]):
        assert r["text"] == n["text"]
        for q, pr in r["probs"].items():
            pn = n["probs"][q]
            tr, tn = max(pr, key=pr.get), max(pn, key=pn.get)
            total += 1
            agree += tr == tn
            per_q.setdefault(f"{r['set']}.{q}", []).append(tr == tn)
            d = max(abs(pr[k] - pn[k]) for k in pr)
            diffs.append(d)
            max_d = max(max_d, d)
            if tr != tn:
                flips.append(f"  {r['set']}.{q}: {tr}({pr[tr]:.2f}) → {tn}({pn[tn]:.2f}) | {r['text'][:70]}")
    print(f"top answer agreement: {agree}/{total} = {agree / total:.1%}")
    print(f"max |Δp|: {max_d:.3f}, mean max-|Δp| per question: {statistics.mean(diffs):.4f}")
    for k, v in per_q.items():
        print(f"  {k:28} {sum(v)}/{len(v)}")
    if flips:
        print("disagreements:")
        print("\n".join(flips))
    print("\ntactical evade_now.prob (ref → new), game threshold 0.55:")
    for r, n in zip(ref["results"], new["results"]):
        if r["set"] == "tactical":
            pr, pn = r["probs"]["evade_now"]["yes"], n["probs"]["evade_now"]["yes"]
            mark = "" if (pr >= 0.55) == (pn >= 0.55) else "  ← threshold flip"
            print(f"  {pr:.3f} → {pn:.3f}  t_left={max(n['probs']['time_left'], key=n['probs']['time_left'].get):22}"
                  f" | {r['text'][23:95]}{mark}")


def main() -> None:
    p = argparse.ArgumentParser()
    sub = p.add_subparsers(dest="cmd", required=True)
    r = sub.add_parser("run")
    r.add_argument("--mode", choices=["reference", "server"], required=True)
    r.add_argument("--model", default="manjunathshiva/opendecider-small")
    r.add_argument("--quant", default="fp8", choices=["fp8", "bf16"])
    r.add_argument("--gpu", default="1")
    r.add_argument("--weight-scale", default="tensor", choices=["tensor", "channel"])
    r.add_argument("--buckets", default="160,224,288,384")
    r.add_argument("--no-graph", action="store_true")
    r.add_argument("--repeat", type=int, default=5)
    r.add_argument("--out", required=True)
    c = sub.add_parser("compare")
    c.add_argument("ref")
    c.add_argument("new")
    a = p.parse_args()
    run(a) if a.cmd == "run" else compare(a)


if __name__ == "__main__":
    main()
