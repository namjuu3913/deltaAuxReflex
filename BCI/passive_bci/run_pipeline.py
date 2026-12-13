"""Passive BCI 파이프라인 실행 (GUI 없이도 동작).

  python run_pipeline.py                      # config.yaml 그대로 (기본: ESP32 cyton_wifi)
  python run_pipeline.py --source mock        # 하드웨어 없이 가상 신호
  python run_pipeline.py --calibrate          # 시작 2초 뒤 10초 기준 측정
  python run_pipeline.py --source mock --mock-mode panic --duration 30
GUI(run_gui.py)는 따로 켜서 붙인다 (localhost UDP). Ctrl+C로 종료.
"""
from __future__ import annotations

import argparse
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))

from passive_bci.config import Config        # noqa: E402
from passive_bci.pipeline import Pipeline   # noqa: E402


def main() -> int:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    ap = argparse.ArgumentParser(description="Passive BCI pipeline")
    ap.add_argument("--config", default=str(HERE / "config.yaml"))
    ap.add_argument("--source", choices=["cyton_wifi", "mock", "replay", "raw_udp"], help="config의 source.type 대신")
    ap.add_argument("--mock-mode", choices=["calm", "relax", "focus", "panic", "frown"])
    ap.add_argument("--replay", help="replay 할 *_raw.csv")
    ap.add_argument("--calibrate", action="store_true", help="시작 직후 기준 측정")
    ap.add_argument("--duration", type=float, default=0.0)
    ap.add_argument("--no-record", action="store_true")
    ap.add_argument("--no-telemetry", action="store_true")
    args = ap.parse_args()

    cfg = Config(args.config)
    if args.source:
        cfg.set("source.type", args.source)
    if args.mock_mode:
        cfg.set("source.mock.mode", args.mock_mode)
    if args.replay:
        cfg.set("source.replay_file", str(Path(args.replay).resolve()))
        cfg.set("source.type", "replay")
    cfg.version = 0     # 시작 전 변경은 재구성 대상 아님
    print(f"[pipeline] source={cfg.get('source.type')}  channels="
          + ", ".join(f"{c['name']}({c['role']})" for c in cfg.enabled_channels())
          + "  → " + ", ".join(f"{t['name']}:{t['port']}" for t in cfg.get("output.targets", []) if t.get("enabled")))
    p = Pipeline(cfg, record=not args.no_record, telemetry=not args.no_telemetry)
    if p.recorder:
        print(f"[pipeline] recording → {p.recorder.base}_*.csv")
    print(f"[pipeline] baseline: {'loaded ' + str(p.baseline.meta.get('created')) if p.baseline.calibrated else 'none (auto, calibrated=false)'}")
    p.run(duration=args.duration, calibrate_at_start=args.calibrate)
    print("[pipeline] stopped")
    return 0


if __name__ == "__main__":
    sys.exit(main())
