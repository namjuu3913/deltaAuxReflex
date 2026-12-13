"""End-to-end pipeline check with synthetic signal (no hardware, no real-time waiting).

  python tests/test_pipeline_mock.py
Switches the signal calm (calibration) → panic → focus → relax and checks the state at the end of each phase.
"""
from __future__ import annotations

import shutil
import sys
import tempfile
from pathlib import Path

import numpy as np

HERE = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(HERE))

from passive_bci.config import Config                 # noqa: E402
from passive_bci.ingest.mock import MockSource        # noqa: E402
from passive_bci.pipeline import Pipeline             # noqa: E402


def run_phase(p: Pipeline, src: MockSource, seconds: float, log: list) -> list:
    out = []
    steps = int(seconds / src.chunk_s)
    for _ in range(steps):
        p.feed(src.read())
        if p.ready_for_tick():
            e = p.tick()
            if e:
                out.append(e)
                log.append(e)
    return out


def summarize(name: str, ests: list, tail_s: float = 5.0) -> dict:
    tail = [e for e in ests if e.t >= ests[-1].t - tail_s]
    m = lambda k: float(np.mean([getattr(e, k) for e in tail]))
    labels = {l: sum(e.label == l for e in tail) for l in ("CALM", "FOCUS", "PANIC")}
    gated = np.mean([e.gated for e in ests]) * 100
    ov = tail[-1].override
    print(f"{name:7s} panic {m('panic'):.2f}  relax {m('relax'):.2f}  load {m('load'):.2f}  labels(last {tail_s:.0f}s) {labels}"
          f"  gated {gated:4.1f}%  override {'YES' if ov.eligible else 'no'} ({ov.reason})")
    return {"panic": m("panic"), "relax": m("relax"), "load": m("load"), "labels": labels, "override": ov.eligible}


def main() -> int:
    tmp = Path(tempfile.mkdtemp(prefix="pbci_test_"))
    shutil.copy(HERE / "config.yaml", tmp / "config.yaml")
    cfg = Config(tmp / "config.yaml")
    cfg.set("source.type", "mock")
    cfg.set("calibration.file", str(tmp / "baseline.json"))
    cfg.version = 0
    seed = int(sys.argv[1]) if len(sys.argv) > 1 else 1
    src = MockSource(cfg, realtime=False, chunk_s=0.04, seed=seed)
    p = Pipeline(cfg, source=src, record=False, telemetry=False, output=False)
    src.start()
    log: list = []
    ok = True

    run_phase(p, src, 3.0, log)
    p.start_calibration(10.0)
    calm = run_phase(p, src, 12.0, log)
    r_calm = summarize("calm", calm)
    ok &= p.baseline.calibrated and p.baseline_path().exists() and p.baseline_path().name == "baseline_mock.json"

    for mode, secs in (("frown", 15.0), ("calm", 8.0), ("panic", 15.0), ("focus", 15.0), ("relax", 15.0), ("calm", 12.0)):
        src.send_command(f"mode {mode}")
        r = summarize(mode, run_phase(p, src, secs, log))
        if mode == "frown":
            ests = [e for e in log[-int(secs / 0.1):]]
            peak = max(e.panic for e in ests)
            emg_gated = np.mean(["emg" in e.gate_reasons for e in ests]) * 100
            any_ov = any(e.override.eligible for e in ests)
            print(f"        frown: panic peak {peak:.2f}, emg-gated {emg_gated:.0f}%, any override {any_ov}, "
                  f"PANIC labels {sum(e.label == 'PANIC' for e in ests)}")
            ok &= peak < 0.6 and not any_ov and r["labels"]["PANIC"] == 0
        elif mode == "panic":
            ok &= r["panic"] > 0.7 and r["labels"]["PANIC"] > 0 and r["override"]
        elif mode == "focus":
            ok &= r["load"] > 0.6 and r["panic"] < 0.6 and r["labels"]["FOCUS"] > 0
        elif mode == "relax":
            ok &= r["relax"] > 0.6 and r["panic"] < 0.5
        else:
            ok &= r["panic"] < 0.5 and not r["override"]

    print(f"\nblinks generated {src._blink_n}, gated updates {np.mean([e.gated for e in log]) * 100:.1f}% of {len(log)}")
    print(f"calm before calibration: panic {r_calm['panic']:.2f} (should be low)")
    print("RESULT:", "PASS" if ok else "FAIL")
    shutil.rmtree(tmp, ignore_errors=True)
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
