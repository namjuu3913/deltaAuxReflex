"""Pipeline core — ingest → dsp → gating → state → output (+ recording, GUI telemetry, control commands).

  feed(chunk)  : raw signal → filters → ring buffer (+ raw recording)
  tick()       : whenever hop_s worth of new samples has accumulated — band power · quality · gates · state · send
  run()        : receiver thread (reads the source) + processing loop (real time). Tests call feed/tick directly.
When structural settings (filters, channels, source) change, only that part is rebuilt.
"""
from __future__ import annotations

import queue
import threading
import time

import numpy as np

from .config import Config
from .dsp import RingBuffer, StreamFilter, band_powers, channel_quality
from .gating import GateManager
from .ingest import EEGSource, make_source
from .output import UdpJsonOutput
from .recorder import Recorder
from .state import Baseline, StateEstimator, extract
from .telemetry import TelemetryServer
from .types import N_CHANNELS, EEGChunk, StateEstimate

BUFFER_S = 10.0   # ring buffer length (GUI waveform display + band power window)


class Pipeline:
    def __init__(self, cfg: Config, source: EEGSource | None = None, record: bool = True,
                 telemetry: bool = True, output: bool = True):
        self.cfg = cfg
        self.source = source
        self._own_source = source is None
        self.baseline = Baseline(float(cfg.get("calibration.min_std", 0.15)), float(cfg.get("calibration.prior_std", 0.4)),
                                 float(cfg.get("calibration.prior_weight_s", 20.0)), float(cfg.get("dsp.hop_s", 0.1)))
        self.baseline.load(self.baseline_path(), cfg.channels())
        self.estimator = StateEstimator(cfg)
        self.gates = GateManager(cfg)
        self.output = UdpJsonOutput(cfg) if output else None
        self.recorder = Recorder(cfg.resolve(cfg.get("record.dir", ".")), cfg.snapshot()) \
            if record and cfg.get("record.enabled", True) else None
        self.telemetry = TelemetryServer(int(cfg.get("telemetry.gui_port", 5011)),
                                         int(cfg.get("telemetry.control_port", 5012))) if telemetry else None
        self.last: StateEstimate | None = None
        self.last_bands: dict | None = None
        self.last_quality: dict = {}
        self.segments = (0, 0)                # segments used for band power / total (artifacts excluded)
        self.events: list[str] = []           # human-readable notifications (console · GUI)
        self._build_dsp()
        self._since_tick = 0
        self._wave_pending: list[tuple[np.ndarray, np.ndarray]] = []
        self._queue: queue.Queue = queue.Queue()
        self._stop = threading.Event()
        self._source_lock = threading.Lock()

    # ─── Build ───
    def _build_dsp(self) -> None:
        c = self.cfg
        self.fs = float(self.source.fs if self.source else c.get("source.fs", 250))
        self.filter = StreamFilter(self.fs, N_CHANNELS, tuple(c.get("dsp.bandpass_hz", [1, 30])),
                                   float(c.get("dsp.notch_hz", 60)), float(c.get("dsp.notch_q", 30)))
        # EMG band — looks separately at the high frequencies the 1–30 Hz filter removes (frown detection)
        self.emg_filter = StreamFilter(self.fs, N_CHANNELS, tuple(c.get("gating.emg.band_hz", [30, 95])),
                                       float(c.get("dsp.notch_hz", 60)), float(c.get("dsp.notch_q", 30)))
        cap = int(self.fs * BUFFER_S)
        self.raw_buf = RingBuffer(cap, N_CHANNELS)
        self.filt_buf = RingBuffer(cap, N_CHANNELS)
        self.emg_buf = RingBuffer(cap, N_CHANNELS)
        self._cfg_version = c.version
        self._source_sig = self._sig()

    def _sig(self) -> tuple:
        return (self.cfg.get("source.type"), self.cfg.get("source.ip"), self.cfg.get("source.tcp_port"),
                self.cfg.get("source.replay_file"))

    def baseline_path(self):
        """Real-board baseline file. Baselines made from mock/replay are stored separately (so the real board never loads a synthetic baseline)."""
        p = self.cfg.resolve(self.cfg.get("calibration.file", "baseline.json"))
        kind = self.cfg.get("source.type", "")
        return p if kind in ("cyton_wifi", "raw_udp") else p.with_name(f"{p.stem}_{kind}{p.suffix}")

    def _note(self, msg: str) -> None:
        self.events.append(f"{time.strftime('%H:%M:%S')} {msg}")
        del self.events[:-50]
        print(f"[pipeline] {msg}", flush=True)

    # ─── Data ───
    def feed(self, chunk: EEGChunk) -> None:
        if len(chunk) == 0:
            return
        y = self.filter.process(chunk.data)
        self.raw_buf.push(chunk.t, chunk.data)
        self.filt_buf.push(chunk.t, y)
        self.emg_buf.push(chunk.t, self.emg_filter.process(chunk.data))
        if self.recorder:
            self.recorder.raw(chunk)
        if self.telemetry:
            self._wave_pending.append((chunk.t, y))
        self._since_tick += len(chunk)

    def ready_for_tick(self) -> bool:
        return self._since_tick >= max(1, int(float(self.cfg.get("dsp.hop_s", 0.1)) * self.fs))

    def tick(self) -> StateEstimate | None:
        self._since_tick = 0
        c = self.cfg
        n = int(float(c.get("dsp.window_s", 2.0)) * self.fs)
        if len(self.filt_buf) < n // 2:
            return None
        t_arr, filt = self.filt_buf.latest(n)
        _, raw = self.raw_buf.latest(n)
        _, emg = self.emg_buf.latest(n)
        t = float(t_arr[-1])
        chans = c.channels()
        q = channel_quality(raw, filt, chans, float(c.get("quality.railed_uv", 180000)),
                            float(c.get("quality.railed_pct", 5)), float(c.get("quality.flat_std_uv", 0.3)),
                            float(c.get("quality.noisy_rms_uv", 60)))
        self.last_quality = q
        state_ch = [ch for ch in c.enabled_channels() if ch["role"] not in ("artifact", "none")]
        gate = self.gates.update(t, filt, self.fs, emg=emg)
        art = c.channel_by_role("artifact")
        reject = self.gates.fp1.segment_threshold() if art else 0.0
        cols = [ch["index"] - 1 for ch in state_ch]
        emg_lim = self.gates.emg.segment_limits(cols)
        bp, used, total = band_powers(filt, self.fs, c.get("dsp.bands"), [ch["name"] for ch in state_ch],
                                      cols, t, filt[:, art[0]["index"] - 1] if art else None, reject,
                                      float(c.get("dsp.segment_max_ptp_uv", 250)),
                                      emg[:, cols] if emg_lim is not None else None, emg_lim)
        self.segments = (used, total)
        if bp is None:                         # the whole window is artifact → freeze this update
            gate.blocked = True
            gate.reasons.append("artifact_window")
            feats = {}
        else:
            self.last_bands = {"theta": bp.theta, "alpha": bp.alpha, "low_beta": bp.low_beta}
            feats = extract(bp, c)
        state_names = {ch["name"] for ch in state_ch}
        clean = not gate.blocked and all(q[n].status == "ok" for n in state_names if n in q)
        if clean:
            self.baseline.feed_auto(t, feats, float(c.get("calibration.auto_baseline_s", 60)))
        res = self.baseline.feed_calibration(t, feats, clean, float(c.get("calibration.min_clean_frac", 0.5)))
        if res == "done":
            self.baseline.save(self.baseline_path(), c.channels())
            self._note(self.baseline.last_result + " → baseline saved")
        elif res == "rejected":
            self._note(self.baseline.last_result)
        z = self.baseline.z(feats, float(c.get("state.z_clip", 4.0))) if feats else (self.last.z if self.last else {})
        est = self.estimator.update(t, z, gate, self.baseline.calibrated, {k: v.status for k, v in q.items()},
                                    muscle_s=self.gates.emg.recent(t), emg_level=self.gates.emg.level)
        est.bands = self.last_bands
        self.last = est
        if self.output:
            self.output.send(est)
        if self.recorder:
            self.recorder.state(est)
        return est

    # ─── Control (GUI · CLI) ───
    def start_calibration(self, seconds: float | None = None) -> None:
        secs = float(seconds or self.cfg.get("calibration.seconds", 10))
        t, _ = self.filt_buf.latest(1)
        self.baseline.start_calibration(float(t[-1]) if len(t) else time.time(), secs)
        self._note(f"calibration started ({secs:.0f} s) — sit still, relax, normal blinking")

    def handle(self, cmd: dict) -> None:
        kind = cmd.get("cmd")
        if kind == "set":
            self.cfg.set(cmd["path"], cmd["value"])
        elif kind == "channel":
            self.cfg.set_channel_enabled(int(cmd["index"]), bool(cmd["enabled"]))
        elif kind == "calibrate":
            self.start_calibration(cmd.get("seconds"))
        elif kind == "save":
            self._note(f"config saved → {self.cfg.save()}")
        elif kind == "source":
            self.cfg.set("source.type", cmd["type"])
        elif kind == "mock_mode" and self.source is not None:
            self.cfg.set("source.mock.mode", cmd["mode"])
            self.source.send_command(f"mode {cmd['mode']}")
        elif kind == "board":
            self._note(f"board cmd {cmd.get('text')!r} → {self.source.send_command(cmd.get('text', '')) if self.source else ''}")

    def _apply_config_changes(self) -> None:
        if self.cfg.version == self._cfg_version:
            return
        if self._sig() != self._source_sig and self._own_source:
            self._note(f"switching source → {self.cfg.get('source.type')}")
            self._restart_source()
        self._build_dsp()
        self._note("DSP rebuilt (filter/channel change)")

    # ─── Real-time run ───
    def _restart_source(self) -> None:
        with self._source_lock:
            if self.source:
                self.source.stop()
            self.source = None
            try:
                src = make_source(self.cfg)
                src.start()
                self.source = src
                self._note(f"source {src.name} started ({src.fs:.0f} Hz)")
            except Exception as e:      # board connection failure etc. — keep running so the GUI can switch to another source
                self._note(f"source start FAILED: {e}")

    def _ingest_loop(self) -> None:
        while not self._stop.is_set():
            with self._source_lock:
                src = self.source
                chunk = src.read() if src else None
            if chunk is not None:
                self._queue.put(chunk)
            else:
                time.sleep(0.004)

    def run(self, duration: float = 0.0, calibrate_at_start: bool = False, status_every: float = 1.0) -> None:
        if self.source is None:
            self._restart_source()
        elif not self._own_source:
            self.source.start()
        self._build_dsp()
        th = threading.Thread(target=self._ingest_loop, daemon=True)
        th.start()
        t0 = time.time()
        next_status = t0 + status_every
        next_tel = t0
        if calibrate_at_start:
            self._calib_pending = True
        try:
            while not self._stop.is_set():
                try:
                    chunk = self._queue.get(timeout=0.02)
                    self.feed(chunk)
                    while not self._queue.empty():
                        self.feed(self._queue.get_nowait())
                except queue.Empty:
                    pass
                if getattr(self, "_calib_pending", False) and len(self.filt_buf) > self.fs * 2:
                    self._calib_pending = False
                    self.start_calibration()
                if self.ready_for_tick():
                    self.tick()
                if self.telemetry:
                    for cmd in self.telemetry.poll_commands():
                        self.handle(cmd)
                    now = time.time()
                    if now >= next_tel:
                        self._send_telemetry()
                        next_tel = now + 1.0 / float(self.cfg.get("telemetry.rate_hz", 20))
                self._apply_config_changes()
                now = time.time()
                if status_every and now >= next_status and self.last:
                    e = self.last
                    print(f"[{now - t0:6.1f}s] {e.label:5s} panic {e.panic:.2f} relax {e.relax:.2f} load {e.load:.2f}"
                          f"  gate {','.join(e.gate_reasons) or '-':10s} cal {'Y' if e.calibrated else 'n'}"
                          f"  override {'YES' if e.override.eligible else 'no '}  "
                          + " ".join(f"{k}:{v}" for k, v in e.quality.items() if v != "off"), flush=True)
                    next_status = now + status_every
                if duration and now - t0 >= duration:
                    break
        except KeyboardInterrupt:
            pass
        finally:
            self._stop.set()
            th.join(timeout=1.0)
            self.close()

    def _send_telemetry(self) -> None:
        if not self._wave_pending:
            ts = np.zeros(0)
            xs = np.zeros((0, N_CHANNELS))
        else:
            ts = np.concatenate([w[0] for w in self._wave_pending])
            xs = np.vstack([w[1] for w in self._wave_pending])
            self._wave_pending.clear()
        e = self.last
        t_now = float(ts[-1]) if len(ts) else time.time()
        fp1 = self.gates.fp1
        emg_g = self.gates.emg
        names = {ch["index"] - 1: ch["name"] for ch in self.cfg.channels()}
        self.telemetry.send({
            "type": "frame", "fs": self.fs, "source": self.source.name if self.source else "none",
            "cfg_version": self.cfg.version,
            "wave": {"t": ts, "x": xs},
            "state": e.to_json_dict() if e else None,
            "z": e.z if e else {},
            "bands": self.last_bands or {},
            "quality": {k: {"status": v.status, "railed_pct": round(v.railed_pct, 2), "rms": round(v.rms_uv, 2)}
                        for k, v in self.last_quality.items()},
            "fp1_ptp": round(getattr(fp1, "last_ptp", 0.0), 1),
            "fp1_threshold": round(getattr(fp1, "effective_threshold", 0.0), 1),
            "segments": list(self.segments),
            "emg": {names.get(col, str(col)): {"rms": round(r, 1), "thr": round(emg_g.threshold.get(col, 0.0), 1)}
                    for col, r in emg_g.rms.items()},
            "emg_level": round(emg_g.level, 2),
            "calib": {"collecting": self.baseline.collecting, "progress": self.baseline.calibration_progress(t_now),
                      "calibrated": self.baseline.calibrated, "meta": self.baseline.meta},
            "events": self.events[-8:],
        })

    def stop(self) -> None:
        self._stop.set()

    def close(self) -> None:
        if self.source and self._own_source:
            self.source.stop()
        self.gates.close()
        if self.output:
            self.output.close()
        if self.recorder:
            self.recorder.close()
        if self.telemetry:
            self.telemetry.close()
