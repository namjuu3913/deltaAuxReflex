"""Passive BCI debug / tuning GUI (PyQtGraph + PySide6).

Runs as a separate process from the core pipeline — receives telemetry over localhost UDP (gui_port) and sends commands (control_port).
If the GUI freezes or closes, the pipeline and game output are unaffected.

  ┌ Top: source · link status · [Start pipeline] · source switch · Mock mode · [Calibrate] progress · [Save config]
  ├ Left: 8 live channel waveforms (filtered) + per-channel On/Off · status (ok/noisy/railed/flat) · RMS · Railed %
  └ Right: state gauges (panic/relax/load) · label · override basis · gate (Fp1 peak-to-peak vs threshold)
            state history graph (60 s) · band power bars · tuning sliders · notification log
"""
from __future__ import annotations

import json
import socket
import subprocess
import sys
import time
from collections import deque
from pathlib import Path

import numpy as np
import pyqtgraph as pg
from PySide6 import QtCore, QtGui, QtWidgets

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT))
from passive_bci.config import Config   # noqa: E402

STATUS_COLOR = {"ok": "#4caf50", "noisy": "#ffb300", "railed": "#e53935", "flat": "#9e9e9e", "off": "#555555"}
STATE_COLOR = {"panic": "#e53935", "relax": "#42a5f5", "load": "#ffb300", "muscle": "#8d6e63"}
LABEL_COLOR = {"CALM": "#4caf50", "FOCUS": "#ffb300", "PANIC": "#e53935"}
BAND_COLOR = {"theta": "#ab47bc", "alpha": "#42a5f5", "low_beta": "#ef5350"}

# (name, config path, min, max, step)
SLIDERS = [
    ("Fp1 gate floor (µV)", "gating.fp1.threshold_uv", 50, 500, 5),
    ("Fp1 adaptive k", "gating.fp1.adaptive_k", 0, 6, 0.1),
    ("Gate hold (s)", "gating.fp1.hold_s", 0, 2, 0.05),
    ("Segment max p-p (µV)", "dsp.segment_max_ptp_uv", 50, 1000, 10),
    ("Noisy RMS (µV)", "quality.noisy_rms_uv", 20, 300, 5),
    ("EMG floor (µV)", "gating.emg.floor_uv", 2, 60, 1),
    ("EMG adaptive k", "gating.emg.adaptive_k", 0, 6, 0.1),
    ("EMG hold (s)", "gating.emg.hold_s", 0, 3, 0.1),
    ("EMA alpha", "state.ema_alpha", 0.01, 1, 0.01),
    ("PANIC on", "state.labels.panic_on", 0, 1, 0.01),
    ("PANIC off", "state.labels.panic_off", 0, 1, 0.01),
    ("FOCUS on (load)", "state.labels.focus_on", 0, 1, 0.01),
    ("FOCUS off (load)", "state.labels.focus_off", 0, 1, 0.01),
    ("Label hold (s)", "state.labels.min_hold_s", 0, 5, 0.1),
    ("Override panic ≥", "state.override.panic_threshold", 0, 1, 0.01),
    ("Override hold (s)", "state.override.min_hold_s", 0, 10, 0.1),
    ("Override latch (s)", "state.override.latch_s", 0, 15, 0.5),
    ("Soft start (panic)", "state.soft.start", 0, 1, 0.01),
    ("Soft full (panic)", "state.soft.full", 0, 1, 0.01),
]


class Link:
    """Receives telemetry + sends commands."""

    def __init__(self, gui_port: int, control_port: int):
        self.rx = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.rx.bind(("127.0.0.1", gui_port))
        self.rx.setblocking(False)
        self.tx = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.ctl = ("127.0.0.1", control_port)

    def poll(self) -> list[dict]:
        out = []
        while True:
            try:
                out.append(json.loads(self.rx.recv(70000)))
            except (BlockingIOError, OSError, ValueError):
                break
        return out

    def send(self, **cmd) -> None:
        self.tx.sendto(json.dumps(cmd).encode(), self.ctl)


class SliderRow(QtWidgets.QWidget):
    def __init__(self, title: str, lo: float, hi: float, step: float, value: float, on_change):
        super().__init__()
        self.lo, self.step = lo, step
        lay = QtWidgets.QHBoxLayout(self)
        lay.setContentsMargins(0, 0, 0, 0)
        lab = QtWidgets.QLabel(title)
        lab.setMinimumWidth(150)
        self.s = QtWidgets.QSlider(QtCore.Qt.Horizontal)
        self.s.setRange(0, int(round((hi - lo) / step)))
        self.val = QtWidgets.QLabel()
        self.val.setMinimumWidth(52)
        self.val.setAlignment(QtCore.Qt.AlignRight | QtCore.Qt.AlignVCenter)
        lay.addWidget(lab)
        lay.addWidget(self.s, 1)
        lay.addWidget(self.val)
        self._on_change = on_change
        self.set_value(value)
        self.s.valueChanged.connect(self._changed)
        self.s.sliderReleased.connect(lambda: self._on_change(self.value()))

    def value(self) -> float:
        return round(self.lo + self.s.value() * self.step, 4)

    def set_value(self, v: float) -> None:
        self.s.blockSignals(True)
        self.s.setValue(int(round((float(v) - self.lo) / self.step)))
        self.s.blockSignals(False)
        self.val.setText(f"{self.value():g}")

    def _changed(self, _):
        self.val.setText(f"{self.value():g}")
        if not self.s.isSliderDown():      # keyboard/click changes are sent immediately (drags on release)
            self._on_change(self.value())


class MainWindow(QtWidgets.QMainWindow):
    WAVE_S = 5.0
    HIST_S = 60.0

    def __init__(self, config_path: Path):
        super().__init__()
        self.cfg = Config(config_path)
        self.config_path = config_path
        self.link = Link(int(self.cfg.get("telemetry.gui_port", 5011)), int(self.cfg.get("telemetry.control_port", 5012)))
        self.fs = float(self.cfg.get("source.fs", 250))
        self.wave = deque()                  # (t, x[8]) chunks
        self.hist = {k: deque() for k in ("t", "panic", "relax", "load", "emg")}
        self.last_frame_wall = 0.0
        self.frame: dict = {}
        self.proc: subprocess.Popen | None = None
        self.setWindowTitle("Passive BCI — debug & tuning")
        self.resize(1500, 900)
        pg.setConfigOptions(antialias=False, background="#111317", foreground="#c8ccd2")
        self._build()
        self.timer = QtCore.QTimer(self)
        self.timer.timeout.connect(self._tick)
        self.timer.start(40)

    # ─── Layout ───
    def _build(self) -> None:
        central = QtWidgets.QWidget()
        self.setCentralWidget(central)
        root = QtWidgets.QVBoxLayout(central)
        root.addLayout(self._build_top())
        split = QtWidgets.QSplitter(QtCore.Qt.Horizontal)
        split.addWidget(self._build_waves())
        split.addWidget(self._build_right())
        split.setSizes([850, 650])
        root.addWidget(split, 1)

    def _build_top(self) -> QtWidgets.QHBoxLayout:
        top = QtWidgets.QHBoxLayout()
        self.conn = QtWidgets.QLabel("waiting for pipeline…")
        self.conn.setMinimumWidth(260)
        top.addWidget(self.conn)
        self.btn_start = QtWidgets.QPushButton("Start pipeline")
        self.btn_start.clicked.connect(self._start_pipeline)
        top.addWidget(self.btn_start)
        top.addSpacing(16)
        top.addWidget(QtWidgets.QLabel("Source"))
        self.src_box = QtWidgets.QComboBox()
        self.src_box.addItems(["cyton_wifi", "mock"])
        self.src_box.setCurrentText(str(self.cfg.get("source.type", "cyton_wifi")))
        self.src_box.activated.connect(lambda _: self.link.send(cmd="source", type=self.src_box.currentText()))
        top.addWidget(self.src_box)
        top.addWidget(QtWidgets.QLabel("Mock"))
        self.mock_box = QtWidgets.QComboBox()
        self.mock_box.addItems(["calm", "relax", "focus", "panic", "frown"])
        self.mock_box.activated.connect(lambda _: self.link.send(cmd="mock_mode", mode=self.mock_box.currentText()))
        top.addWidget(self.mock_box)
        top.addSpacing(16)
        self.btn_cal = QtWidgets.QPushButton(f"Baseline Calibration ({self.cfg.get('calibration.seconds', 10):g} s)")
        self.btn_cal.clicked.connect(lambda: self.link.send(cmd="calibrate", seconds=float(self.cfg.get("calibration.seconds", 10))))
        top.addWidget(self.btn_cal)
        self.cal_bar = QtWidgets.QProgressBar()
        self.cal_bar.setRange(0, 100)
        self.cal_bar.setMaximumWidth(140)
        top.addWidget(self.cal_bar)
        self.cal_label = QtWidgets.QLabel("not calibrated")
        top.addWidget(self.cal_label)
        top.addStretch(1)
        top.addWidget(QtWidgets.QLabel("Scale"))
        self.scale_box = QtWidgets.QComboBox()
        self.scale_box.addItems(["50 µV", "100 µV", "200 µV", "500 µV", "1000 µV"])
        self.scale_box.setCurrentText("200 µV")
        top.addWidget(self.scale_box)
        btn_save = QtWidgets.QPushButton("Save config")
        btn_save.clicked.connect(lambda: self.link.send(cmd="save"))
        top.addWidget(btn_save)
        return top

    def _build_waves(self) -> QtWidgets.QWidget:
        w = QtWidgets.QWidget()
        lay = QtWidgets.QHBoxLayout(w)
        lay.setContentsMargins(0, 0, 0, 0)
        side = QtWidgets.QVBoxLayout()
        self.ch_checks, self.ch_info = [], []
        chans = {c["index"]: c for c in self.cfg.channels()}
        for i in range(1, 9):
            c = chans.get(i, {"name": f"ch{i}", "role": "none", "enabled": False})
            box = QtWidgets.QVBoxLayout()
            cb = QtWidgets.QCheckBox(f"{i} {c['name']}  ({c['role']})")
            cb.setChecked(bool(c.get("enabled")))
            cb.toggled.connect(lambda on, idx=i: self.link.send(cmd="channel", index=idx, enabled=on))
            info = QtWidgets.QLabel("-")
            info.setStyleSheet("color:#888")
            box.addWidget(cb)
            box.addWidget(info)
            side.addLayout(box, 1)
            self.ch_checks.append(cb)
            self.ch_info.append(info)
        lay.addLayout(side)
        self.wave_plot = pg.PlotWidget()
        self.wave_plot.setMouseEnabled(x=False, y=False)
        self.wave_plot.hideAxis("left")
        self.wave_plot.setLabel("bottom", "s")
        self.curves = [self.wave_plot.plot(pen=pg.mkPen("#c8ccd2", width=1)) for _ in range(8)]
        lay.addWidget(self.wave_plot, 1)
        return w

    def _build_right(self) -> QtWidgets.QWidget:
        w = QtWidgets.QWidget()
        lay = QtWidgets.QVBoxLayout(w)
        lay.setContentsMargins(0, 0, 0, 0)
        # state gauges
        g = QtWidgets.QGridLayout()
        self.gauges = {}
        for r, k in enumerate(("panic", "relax", "load", "muscle")):
            g.addWidget(QtWidgets.QLabel(k), r, 0)
            bar = QtWidgets.QProgressBar()
            bar.setRange(0, 1000)
            bar.setTextVisible(False)
            bar.setStyleSheet(f"QProgressBar::chunk {{ background: {STATE_COLOR[k]}; }}")
            g.addWidget(bar, r, 1)
            val = QtWidgets.QLabel("-")
            val.setMinimumWidth(40)
            g.addWidget(val, r, 2)
            self.gauges[k] = (bar, val)
        self.label_big = QtWidgets.QLabel("—")
        self.label_big.setAlignment(QtCore.Qt.AlignCenter)
        f = self.label_big.font()
        f.setPointSize(22)
        f.setBold(True)
        self.label_big.setFont(f)
        self.label_big.setMinimumWidth(130)
        g.addWidget(self.label_big, 0, 3, 4, 1)
        lay.addLayout(g)
        self.override_lbl = QtWidgets.QLabel("override: -")
        self.override_lbl.setWordWrap(True)
        lay.addWidget(self.override_lbl)
        self.gate_lbl = QtWidgets.QLabel("gate: -")
        lay.addWidget(self.gate_lbl)
        # state history
        self.hist_plot = pg.PlotWidget()
        self.hist_plot.setYRange(0, 1)
        self.hist_plot.setMouseEnabled(x=False, y=False)
        self.hist_plot.setMaximumHeight(170)
        self.hist_plot.addLegend(offset=(5, 5))
        self.hist_curves = {k: self.hist_plot.plot(pen=pg.mkPen(STATE_COLOR[k], width=2), name=k)
                            for k in ("panic", "relax", "load")}
        self.emg_curve = self.hist_plot.plot(pen=pg.mkPen(STATE_COLOR["muscle"], width=1, style=QtCore.Qt.DashLine),
                                             name="muscle (÷2)")
        lay.addWidget(self.hist_plot)
        # band power bars (channel × band, ln µV²)
        self.band_plot = pg.PlotWidget()
        self.band_plot.setMaximumHeight(170)
        self.band_plot.setMouseEnabled(x=False, y=False)
        self.band_plot.setLabel("left", "ln µV²")
        self.band_plot.addLegend(offset=(-5, 5))   # top right
        self.band_bars = {}
        for b, col in BAND_COLOR.items():
            item = pg.BarGraphItem(x=[], height=[], width=0.25, brush=col, name=b)
            self.band_plot.addItem(item)
            self.band_bars[b] = item
        lay.addWidget(self.band_plot)
        # sliders
        box = QtWidgets.QGroupBox("Tuning (sent live · [Save config] writes config.yaml)")
        sl = QtWidgets.QVBoxLayout(box)
        self.sliders = {}
        for title, path, lo, hi, step in SLIDERS:
            row = SliderRow(title, lo, hi, step, float(self.cfg.get(path, lo)),
                            lambda v, p=path: self.link.send(cmd="set", path=p, value=v))
            sl.addWidget(row)
            self.sliders[path] = row
        lay.addWidget(box)
        # notifications
        self.log = QtWidgets.QPlainTextEdit()
        self.log.setReadOnly(True)
        self.log.setMaximumHeight(110)
        lay.addWidget(self.log)
        return w

    # ─── Pipeline launch ───
    def _start_pipeline(self) -> None:
        if self.proc and self.proc.poll() is None:
            return
        flags = getattr(subprocess, "CREATE_NEW_CONSOLE", 0)
        args = [sys.executable, str(ROOT / "run_pipeline.py"), "--config", str(self.config_path)]
        if self.src_box.currentText() == "mock":
            args += ["--source", "mock"]
        self.proc = subprocess.Popen(args, cwd=str(ROOT), creationflags=flags)
        self.conn.setText("starting pipeline…")

    # ─── Updates ───
    def _tick(self) -> None:
        frames = self.link.poll()
        for fr in frames:
            self._ingest(fr)
        age = time.time() - self.last_frame_wall
        if self.last_frame_wall == 0 or age > 2.0:
            self.conn.setText("⚠ no data from pipeline" + ("" if self.last_frame_wall == 0 else f" ({age:.0f} s)"))
            self.conn.setStyleSheet("color:#ffb300")
            self.btn_start.setEnabled(not (self.proc and self.proc.poll() is None))
        else:
            self.conn.setText(f"● {self.frame.get('source', '?')}  {self.frame.get('fs', 0):.0f} Hz")
            src = self.frame.get("source", "")
            if src in ("cyton_wifi", "mock") and not self.src_box.view().isVisible() and self.src_box.currentText() != src:
                self.src_box.setCurrentText(src)          # show the source that is actually running
            self.conn.setStyleSheet("color:#4caf50")
            self.btn_start.setEnabled(False)
        if frames:
            self._draw()

    def _ingest(self, fr: dict) -> None:
        self.frame = fr
        self.last_frame_wall = time.time()
        self.fs = float(fr.get("fs", self.fs))
        w = fr.get("wave", {})
        t, x = np.asarray(w.get("t", [])), np.asarray(w.get("x", []))
        if len(t):
            self.wave.append((t, x.reshape(len(t), -1)))
            while self.wave and self.wave[-1][0][-1] - self.wave[0][0][-1] > self.WAVE_S:
                self.wave.popleft()
        st = fr.get("state")
        if st:
            self.hist["t"].append(st["t"])
            for k in ("panic", "relax", "load"):
                self.hist[k].append(st[k])
            self.hist["emg"].append(min(float(fr.get("emg_level", 0.0)) / 2.0, 1.0))
            while self.hist["t"] and st["t"] - self.hist["t"][0] > self.HIST_S:
                for d in self.hist.values():
                    d.popleft()

    def _draw(self) -> None:
        fr = self.frame
        # waveforms
        if self.wave:
            t = np.concatenate([a for a, _ in self.wave])
            x = np.vstack([b for _, b in self.wave])
            t = t - t[-1]
            span = float(self.scale_box.currentText().split()[0])
            q = fr.get("quality", {})
            names = {c["index"]: c["name"] for c in self.cfg.channels()}
            for i in range(8):
                name = names.get(i + 1, f"ch{i + 1}")
                st = q.get(name, {}).get("status", "off")
                off = (7 - i) * span
                y = np.clip(x[:, i], -span / 2, span / 2) + off if x.shape[1] > i else np.zeros_like(t)
                self.curves[i].setData(t, y, pen=pg.mkPen(STATUS_COLOR.get(st, "#888"), width=1))
            self.wave_plot.setYRange(-span / 2, 7.5 * span, padding=0)
            self.wave_plot.setXRange(-self.WAVE_S, 0, padding=0)
        for i, c in enumerate(sorted(self.cfg.channels(), key=lambda c: c["index"])):
            q = fr.get("quality", {}).get(c["name"])
            if q:
                e = fr.get("emg", {}).get(c["name"])
                emg_txt = f"  EMG {e['rms']:.0f}/{e['thr']:.0f}" if e else ""
                self.ch_info[i].setText(f"{q['status']}  {q['rms']:.1f} µVrms  railed {q['railed_pct']:.1f}%{emg_txt}")
                self.ch_info[i].setStyleSheet(f"color:{STATUS_COLOR.get(q['status'], '#888')}")
        # state
        st = fr.get("state")
        if st:
            for k, (bar, val) in self.gauges.items():
                if k == "muscle":
                    lv = float(fr.get("emg_level", 0.0))
                    bar.setValue(int(min(lv / 2.0, 1.0) * 1000))       # 1.0 (threshold) = half
                    val.setText(f"{lv:.1f}×")
                    continue
                bar.setValue(int(st[k] * 1000))
                val.setText(f"{st[k]:.2f}")
            self.label_big.setText(st["label"])
            self.label_big.setStyleSheet(f"color:{LABEL_COLOR.get(st['label'], '#ccc')}")
            ov = st["override"]
            soft = st.get("soft", {})
            tag = ("LATCHED" if ov.get("latched") else "ELIGIBLE") if ov["eligible"] else "no"
            self.override_lbl.setText(f"override: {tag}  · soft readiness {soft.get('readiness', 0):.2f}  — {ov['reason']}")
            self.override_lbl.setStyleSheet("color:#e53935; font-weight:bold" if ov["eligible"] else "color:#c8ccd2")
            gr = ", ".join(st.get("gate_reasons", [])) or "open"
            seg = fr.get("segments", [0, 0])
            self.gate_lbl.setText(f"gate: {gr}   Fp1 p-p {fr.get('fp1_ptp', 0):.0f} / threshold {fr.get('fp1_threshold', 0):.0f} µV"
                                  f"   clean segments {seg[0]}/{seg[1]}")
            self.gate_lbl.setStyleSheet("color:#ffb300" if st.get("gated") else "color:#4caf50")
        if self.hist["t"]:
            ht = np.array(self.hist["t"]) - self.hist["t"][-1]
            for k, c in self.hist_curves.items():
                c.setData(ht, np.array(self.hist[k]))
            self.emg_curve.setData(ht, np.array(self.hist["emg"]))
            self.hist_plot.setXRange(-self.HIST_S, 0, padding=0)
        # band power
        bands = fr.get("bands") or {}
        names = list((bands.get("alpha") or {}).keys())
        if names:
            for j, b in enumerate(BAND_COLOR):
                vals = [np.log(max(bands.get(b, {}).get(n, 1e-6), 1e-6)) for n in names]
                self.band_bars[b].setOpts(x=np.arange(len(names)) + (j - 1) * 0.27, height=vals, width=0.25)
            ax = self.band_plot.getAxis("bottom")
            ax.setTicks([list(enumerate(names))])
        # calibration
        cal = fr.get("calib", {})
        self.cal_bar.setValue(int(cal.get("progress", 0) * 100) if cal.get("collecting") else (100 if cal.get("calibrated") else 0))
        if cal.get("collecting"):
            self.cal_label.setText("calibrating… sit still")
            self.cal_label.setStyleSheet("color:#ffb300")
        elif cal.get("calibrated"):
            m = cal.get("meta", {})
            self.cal_label.setText(f"calibrated {m.get('created', '')} ({m.get('clean_frac', '')} clean)")
            self.cal_label.setStyleSheet("color:#4caf50")
        else:
            self.cal_label.setText("not calibrated")
            self.cal_label.setStyleSheet("color:#ffb300")
        ev = fr.get("events", [])
        text = "\n".join(ev)
        if text != self.log.toPlainText():
            self.log.setPlainText(text)
            self.log.verticalScrollBar().setValue(self.log.verticalScrollBar().maximum())

    def closeEvent(self, e: QtGui.QCloseEvent) -> None:
        # leave a GUI-launched pipeline running (so game output is not interrupted) — stop it with Ctrl+C in its console window
        super().closeEvent(e)
