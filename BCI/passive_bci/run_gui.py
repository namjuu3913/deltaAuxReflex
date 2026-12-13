"""Passive BCI 디버그 · 튜닝 GUI 실행 (파이프라인과 별도 프로세스).

  python run_gui.py                 # 파이프라인이 돌고 있으면 바로 붙음, 아니면 [Start pipeline]
  python run_gui.py --screenshot out.png --quit-after 6   # (시험용) 화면 저장 후 종료
"""
from __future__ import annotations

import argparse
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--config", default=str(HERE / "config.yaml"))
    ap.add_argument("--screenshot", default="")
    ap.add_argument("--quit-after", type=float, default=0.0)
    args = ap.parse_args()

    from PySide6 import QtCore, QtWidgets
    from gui.main_window import MainWindow

    app = QtWidgets.QApplication(sys.argv)
    app.setStyle("Fusion")
    pal = app.palette()
    for role, col in (("Window", "#1a1d22"), ("Base", "#111317"), ("Text", "#c8ccd2"), ("WindowText", "#c8ccd2"),
                      ("Button", "#2a2e35"), ("ButtonText", "#c8ccd2")):
        from PySide6.QtGui import QColor, QPalette
        pal.setColor(getattr(QPalette.ColorRole, role), QColor(col))
    app.setPalette(pal)
    win = MainWindow(Path(args.config))
    win.show()
    if args.quit_after > 0:
        def done():
            if args.screenshot:
                win.grab().save(args.screenshot)
            app.quit()
        QtCore.QTimer.singleShot(int(args.quit_after * 1000), done)
    return app.exec()


if __name__ == "__main__":
    sys.exit(main())
