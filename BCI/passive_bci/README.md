# Passive BCI pipeline

Estimates **panic · relax (inattention) · load (cognitive load)** in real time (10 Hz) from forehead EEG
recorded by an ESP32-S3 + ADS1299 board (OpenBCI Cyton + WiFi Shield style), and sends them to the game together
with a **basis (override)** for AI intervention.
The GUI runs as a separate process (the pipeline and game output keep running if it is closed).

## Running

```
start_bci.bat            pipeline (real board) + GUI
start_bci.bat mock       synthetic signal + GUI (no hardware)
start_bci.bat nogui      pipeline only

.venv\Scripts\python.exe run_pipeline.py [--source mock|cyton_wifi|replay|raw_udp] [--mock-mode calm|relax|focus|panic|frown]
                                         [--replay session_logs\bci_..._raw.csv] [--calibrate] [--duration s] [--no-record]
.venv\Scripts\python.exe run_gui.py      (offers [Start pipeline] if no pipeline is running)
.venv\Scripts\python.exe tests\test_pipeline_mock.py [seed]
```

- Dedicated virtual environment `.venv` (Python 3.12, `requirements.txt`: numpy scipy pyyaml brainflow==5.24.0 pyqtgraph PySide6).
- **Close the OpenBCI GUI** — the ESP32 accepts only one TCP client.
- On first run, allow incoming TCP 6677 when the Windows firewall asks (if blocked, the ESP32 serial log shows `connect FAILED`).

## Procedure

1. Attach electrodes (Ag/AgCl gel stickers: clean with alcohol, let dry, use fresh stickers) → **let it settle for 2–5 minutes**
2. `start_bci.bat` → wait until every waveform in the GUI is green (ok) and nothing but Fp1 swings widely
3. **Baseline Calibration (10 s)** — hands off, relax jaw and forehead, blink normally
   - If fewer than 50% of updates are clean, the calibration is rejected with a reason → try again
4. Only after "calibrated" is shown are values applied in game and an override basis can appear

## Layout

```
config.yaml                 all channel, filter, gating, state and output settings (rewritten by GUI [Save config])
run_pipeline.py / run_gui.py
passive_bci/
  config.py                 yaml load · save · live changes (rebuilds DSP/source on structural changes)
  types.py                  EEGChunk · BandPowers · GateStatus · OverrideBasis · StateEstimate
  ingest/                   EEGSource abstract interface
    cyton_wifi.py           BrainFlow CYTON_WIFI_BOARD (default) — sends ~6 (250 Hz) after connecting + reapplies channel settings
    mock.py                 synthetic signal (calm/relax/focus/panic/frown, blinks, slow drift)
    replay.py               *_raw.csv playback
    raw_packet.py           direct 33-byte packet parsing + UDP (for firmware switched to UDP)
  dsp/                      ring buffer · streaming filters (1–30 Hz + 60 Hz notch) · band power · channel quality
  gating/                   fp1_artifact (blinks) · emg (muscle) · imu (HMD angular velocity, hook) · GateManager
  state/                    features (role-based) · baseline (calibration) · estimator (scores · labels · basis)
  output/udp_json.py        state JSON sender (targets: godot 5007, ue5 5009 off)
  telemetry.py              GUI ↔ core (5011 / 5012)
  recorder.py               session_logs/bci_<time>_raw.csv · _state.csv · _meta.json
gui/main_window.py          PyQtGraph GUI
tests/test_pipeline_mock.py end-to-end synthetic signal test
```

## Channels (config.yaml `channels`)

| index | name | role | purpose |
|---|---|---|---|
| 1 | F3 | frontal_left | tension · panic, alpha asymmetry |
| 2 | F4 | frontal_right | 〃 |
| 3 | Fz | frontal_mid | cognitive load (theta) |
| 4 | Fp1 | artifact | blink/EMG gating only (excluded from state) |
| 5–8 | C3 · Cz · C4 · Pz | none | `enabled: false` — enable and assign a role to join immediately |

Code looks channels up by **role**, not by number. Add features for new roles (e.g. parietal) in `state/features.py`.

Board: gain ×24, `reference: SRB1` (SRB1 On / SRB2 Off), Bias On. Switching to `reference: SRB2` gives the OpenBCI default layout.

## Processing

1. **Filters**: 1–30 Hz band-pass (4th order) + 60 Hz notch (stateful streaming). A separate 30–95 Hz path for EMG.
2. **Band power**: mean over 1 s segments (50% overlap) in a 2 s window. θ 4–8, α 8–12, low-β 13–20 Hz. Segments are excluded when:
   - Fp1 peak-to-peak > effective threshold × 1.6 (blink)
   - state channel peak-to-peak > 250 µV (motion · contact)
   - state channel EMG RMS > threshold (frowning)
   - if no clean segment remains, that update is frozen (`artifact_window`)
3. **Gates** (scores freeze while blocked):
   - `fp1_spike`: 0.25 s peak-to-peak > max(150 µV, 2.5 × typical median), held 0.5 s
   - `emg`: 30–95 Hz RMS > max(10 µV, 2 × per-channel typical median), held 1 s
   - `imu_rotation`: HMD angular velocity > 60 °/s (hook, off)
4. **Quality**: railed (≥ 5% saturated) · flat · noisy (filtered RMS > 60 µV) · off
5. **Features** (ln power): low_beta, beta_alpha, withdrawal (= ln α_F3 − ln α_F4), alpha, theta_mid, theta_alpha
6. **Baseline**: median and std over clean updates during calibration. The std is blended with a typical value of 0.4 weighted as 20 s of data
   (10 s alone underestimates slow drift → normal swings look like panic). Before calibration, a provisional baseline from the last 60 s is used (`calibrated=false`).
   The real-board baseline is `baseline.json`; mock/replay use `baseline_mock.json` etc. so they never mix.
7. **Scores**: sigmoid(gain × (Σ w·z / Σ|w| − offset)), EMA 0.2
   - panic = low_beta 0.5 + beta_alpha 0.3 + withdrawal 0.2
   - relax = alpha 0.6 − low_beta 0.4
   - load = theta_mid 0.6 + theta_alpha 0.4
8. **Labels** (compatible with the game's Bio-FSM): PANIC (on 0.70 / off 0.55) > FOCUS (load 0.60 / 0.45) > CALM, **must hold ≥ 1 s to switch**.
9. **Override basis**: panic ≥ 0.70 sustained for **1.5 s** + calibrated + state channels ok + **3 s since the last EMG** → `eligible`.
   Once confirmed it is **latched for 5 s** (`latched`). The reason sentence (English) goes straight into game logs and NIL/LLM prompts.
10. **Soft readiness**: fast-smoothed (0.5) panic mapped from 0.4–0.7 to 0–1 — about 0.6 s delay, no hold condition (for the game's L3 layer).

## Output format

UDP JSON (default 127.0.0.1:5007, 10 Hz):

```json
{"v":1,"t":1795822882.01,"seq":49,"panic":0.81,"relax":0.12,"load":0.40,"label":"PANIC",
 "gated":false,"gate_reasons":[],"calibrated":true,
 "quality":{"F3":"ok","F4":"ok","Fz":"ok","Fp1":"ok","C3":"off","Cz":"off","C4":"off","Pz":"off"},
 "emg":0.23,
 "override":{"eligible":true,"level":0.81,"held_s":2.3,"latched":false,"latch_left_s":0.0,
             "reason":"pilot EEG panic 0.81 above 0.70 for 2.3 s (calibrated, signal ok)"},
 "soft":{"readiness":1.0,"panic_fast":0.86}}
```

Example reasons when there is no basis: `EEG not usable for override: no calibrated baseline`, `signal F4 noisy`,
`muscle artifact (EMG) 0.3 s ago, needs 3 s clear`; while frozen, `[held: fp1_spike, emg]` is appended.

## Measured latency (synthetic signal, step change)

| metric | latency |
|---|---|
| soft readiness ≥ 0.5 | ~0.6 s |
| panic score ≥ 0.7 | ~1.1 s |
| PANIC label | ~2.1 s |
| override basis | ~2.5 s |
| basis released (after panic ends, incl. latch) | ~6.7 s |

In practice, brain response time and artifact freezes add to this → use EEG for "readiness" and "basis", and behavioral signals (game L4) for instant decisions.

## GUI

- Per-channel live waveforms (quality colors), On/Off, RMS · Railed % · EMG current/threshold
- panic / relax / load / muscle gauges, label, override basis · soft readiness, gate status (Fp1 peak-to-peak / threshold / clean segments)
- 60 s state graph, per-channel θ/α/β bars
- Sliders: Fp1 gate · EMG · segment · noisy · EMA · label thresholds · label hold · override (threshold · hold · latch) · soft range → applied immediately, saved with **[Save config]**
- Baseline Calibration button · progress · result, source switch (board / mock), mock mode

## Test summary

- Synthetic signal: calm / panic / focus / relax are separated; **repeated frowning produces zero PANIC and zero overrides** (8 seeds).
- Real board: stable 250 Hz reception. Confirmed that poor electrode/reference contact is flagged noisy and calibration is rejected.
- Open work: tune weights and thresholds on real human data, measure EMG thresholds, VR (connect the IMU gate, test bipolar montage).
