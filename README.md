# deltaAuxReflex

**A local, distributed AI copilot for a 6-DoF mecha flight sim.** You fly. A stack of small and large models running on your own machines watches the fight, takes voice commands, and steps in when you are about to get hit.

> **Disclaimer:** This is a rough MVP. The Unity client/glue code was heavily vibe-coded to quickly test the idea, so expect some rough edges. The main focus is the local distributed AI copilot pipeline.
>
> **Origin story:** This started as a side-project detour when I got bored grinding on our main multimodal AI character project, **[Project_deltaAnima](https://github.com/deltaAnima/Project_deltaAnima)**. Instead of building a backend from scratch, I took the exact same low-latency STT/TTS/LLM services and multi-node ESXi homelab infrastructure we built for `deltaAnima` and dropped them straight into a VR mecha cockpit.

---

## Demos

### 1. Full Local AI Copilot in VR (Unity 6)
End-to-end voice command tool calling, RWR tactical briefings, gaze-assisted targeting, and decision-model missile evasion running locally across the homelab cluster:

[![deltaAuxReflex — Unity 6 VR AI Copilot Demo](https://img.youtube.com/vi/LlMkRJD6vBc/maxresdefault.jpg)](https://www.youtube.com/watch?v=LlMkRJD6vBc)

### 2. Closed-Loop EEG / Passive BCI Override (Godot 4 Prototype)
> **Note:** In the VR build above, headset strap pressure and neck rotation introduce strong EMG and motion artifacts into the scalp electrodes. The desktop Godot 4 prototype clip below captures the **clean, full closed-loop EEG integration**—where real-time panic/workload states from the 8-channel `ADS1299 + ESP32-S3` pipeline actively trigger thrust boosts and shift fly-by-wire override authority to the AI copilot.

[![deltaAuxReflex — Godot 4 Passive BCI / EEG Closed-Loop Demo](https://img.youtube.com/vi/qHrIeBMKxBE/maxresdefault.jpg)](https://www.youtube.com/watch?v=qHrIeBMKxBE)

## What it does

| Layer | Model / service | Job | Latency budget (target) |
|---|---|---|---|
| **Decision Model** | OpenDecider-small (FP8) on a small GPU | Tactical "evade now?" decision on every missile threat | ~50–100 ms, UDP |
| **LLM** | Any OpenAI-compatible model with tool calling (e.g. Qwen on SGLang) | Voice/text commands → tool calls (missiles, CIWS, FBW mode, map layers); target priority | ~0.3–1 s |
| **STT / TTS** | Your own speech servers | Push-to-talk → text; spoken radio replies | streaming |
| **Biosignals** *(optional)* | EEG (ESP32 + ADS1299) and webcam gaze | Panic detection → AI may take over evasion; "shoot *that*" via gaze | 10 Hz / 60 Hz |

> **Latency:** the numbers above are design targets. Backend latency for the demo homelab is measured in [HomeLabSetting_Justin.md](./HomeLabSetting_Justin.md#8-measured-latency): about 0.42 s from push-to-talk release to action, 0.2 s to the first TTS audio, and 0.4–0.56 s for LLM target priority (medians). Full end-to-end latency inside Unity has not been measured yet. Use [`edge_bridge/bench_latency.py`](edge_bridge/bench_latency.py) to measure your own backends (see [Measuring latency](#measuring-latency)).

The fly-by-wire has three AI intervention layers: **L3** = LLM + decision model, **L2** = LLM only, **L1** = no AI. On top of that, a "Barebone" mode turns all assists off.

## Architecture

```mermaid
flowchart LR
    subgraph PC["Game PC"]
        U["Unity client<br/>deltaAuxReflexUnity"]
        EB["Edge bridge<br/>edge_bridge/bridge.py"]
        GZ["Gaze tracker<br/>Backend_python/eyetracker"]
        BCI["Passive BCI pipeline<br/>BCI/passive_bci"]
    end

    subgraph BYO["Your backends (BYO)"]
        LLM["LLM server<br/>OpenAI-compatible /v1"]
        DEC["Decision server<br/>OpenDecider/flight_server"]
        STT["STT server"]
        TTS["TTS server"]
    end

    EEG["ESP32 + ADS1299<br/>EEG headband"] -- "Wi-Fi / TCP 6677" --> BCI
    BCI -- "UDP 5007 JSON (panic/relax/load)" --> U
    GZ -- "UDP 4242 gaze" --> U

    U <-- "WebSocket EDGE_WS_URL<br/>PTT audio up, actions + radio down" --> EB
    EB -- "HTTP multipart WAV" --> STT
    EB -- "chat.completions + tools" --> LLM
    EB -- "ws/http text → audio stream" --> TTS

    U -- "UDP DECISION_BASE_URL<br/>JSON in, float32[] out" --> DEC
    U -- "HTTP chat.completions<br/>(target priority, JSON schema)" --> LLM
```

<details>
<summary>ASCII version</summary>

```
                    ┌──────────────────────── Game PC ────────────────────────┐
 EEG headband ─TCP─▶│ BCI/passive_bci ──UDP 5007──┐                            │
 Webcam ───────────▶│ Backend_python/eyetracker ─UDP 4242─┐                    │
                    │                              ▼       ▼                   │
                    │                        ┌──────────────────┐              │
                    │                        │  Unity client    │──UDP──────────────▶ Decision server (OpenDecider)
                    │                        │  (cockpit, FBW,  │──HTTP─────────────▶ LLM  (target priority)
                    │                        │   HUD, combat)   │              │
                    │                        └────────▲─────────┘              │
                    │                          WebSocket (PTT audio / actions / radio)
                    │                        ┌────────┴─────────┐              │
                    │                        │  edge_bridge     │──HTTP─────────────▶ STT server
                    │                        │  STT→LLM→TTS     │──HTTP─────────────▶ LLM  (tool calls)
                    │                        └──────────────────┘──WS/HTTP──────────▶ TTS server
                    └─────────────────────────────────────────────────────────┘
```

</details>

Every arrow to the right is a URL in `.env`. Run them all on one box with `127.0.0.1`, or spread them over a homelab; see [HomeLabSetting_Justin.md](./HomeLabSetting_Justin.md) for the setup used in the demo.

## Repository layout

| Path | What |
|---|---|
| `deltaAuxReflexUnity/` | Unity 6 (6000.3) URP project, PC VR (OpenXR) + keyboard/mouse + HOSAS/HOTAS. Runtime code in `Assets/DeltaAux/Runtime/` (AI, Flight, Combat, Hud, Audio, Input, Session) |
| `edge_bridge/` | Python Edge bridge: WebSocket server for Unity, STT → LLM tool call → Unity action, TTS radio. **Backend adapters in `edge_bridge/adapters/`** |
| `OpenDecider/flight_server/` | UDP decision server around OpenDecider (CUDA-graph, FP8), question sets as JSON |
| `BCI/` | ESP32-S3 + ADS1299 firmware (OpenBCI Cyton Wi-Fi emulation), passive BCI pipeline + GUI, OpenBCI bridge |
| `Backend_python/eyetracker/` | Webcam gaze tracker (MediaPipe + OpenVINO) |
| `godotextension/` | C++ fly-by-wire core and UDP/BCI receiver (GDExtension from the legacy Godot prototype) |
| `Tools/fbw_parity/` | Parity test: C++ FBW core vs. the Unity C# port |
| `.env.example` | Every endpoint and switch |

> **Legacy:** the project started as a Godot 4 prototype (`delta-aux-reflex/`). The Unity client replaced it, and the Godot project is not part of this repository. Only its C++ core (`godotextension/`) is kept.

---

## Quick start

The game runs on its own. You only need the AI backends for the voice copilot, LLM target priority and the decision model.

### Option A: Standalone Mode (No AI Backends Required)

What works with Unity alone:

- 6DoF flight with the fly-by-wire modes (keyboard + mouse, HOSAS/HOTAS, or PC VR)
- Combat: guns, missiles, CIWS, countermeasures, enemy drones, SAM / SPAAG / MANPADS sites
- Rule-based missile evasion and target priority (the built-in fallbacks behind the AI stages)
- Cockpit warnings with the pre-generated `Vivian` voice clips

Steps:

1. Install Unity **6000.3.x** with the URP and OpenXR packages (resolved from `Packages/manifest.json`).
2. Open `deltaAuxReflexUnity/` in Unity.
3. Run **DeltaAux → Build Flight Test Scene** once (or open `Assets/Scenes/FlightTest.unity`), then press **Play**.

No `.env`, Python or GPU server is needed. Optionally, put `ENABLE_DECISION=false` in `deltaAuxReflexUnity/.env` so Unity doesn't try to reach a decision server. Without servers, voice commands and AI target priority are unavailable, and the game uses its rule-based fallbacks.

### Option B: Full AI Copilot Stack (BYO-Backend)

Adds the voice copilot (STT → LLM tool calls → actions, spoken radio replies), LLM target priority and the decision model for evasion. Bring your own servers for each stage.

#### 0. Prerequisites

- Windows 10/11 (the launcher scripts are `.bat`; the Python parts are cross-platform)
- Unity **6000.3.x**, as in Option A
- Python 3.12+ (one virtualenv per component)
- An **OpenAI-compatible LLM** with tool calling. Anything from a local SGLang/vLLM/llama.cpp server to a hosted API works.
- *Optional:* an NVIDIA GPU for the decision server, plus STT/TTS servers, an EEG headband and a webcam

#### 1. Configure

```bash
cp .env.example .env      # Windows: copy .env.example .env
```

Fill in at least `LLM_BASE_URL`, `LLM_MODEL` (and `LLM_API_KEY` if your server needs one). You don't have something? Switch the stage off:

```ini
ENABLE_STT=false        # no speech server: type commands into the bridge console instead
ENABLE_TTS=false        # no TTS server: Unity plays its built-in voice clips for acknowledgements
ENABLE_DECISION=false   # no GPU for the decision model: evasion only fires from the built-in rule triggers
```

Disabled stages are skipped quietly. Nothing errors and nothing retries.

#### 2. Install the Python parts

```bash
cd edge_bridge && python -m venv .venv && .venv\Scripts\pip install -r requirements.txt && cd ..
cd OpenDecider && python -m venv .venv && .venv\Scripts\pip install -r requirements.txt && cd ..     # if ENABLE_DECISION=true
cd Backend_python && python -m venv .venv && .venv\Scripts\pip install -r requirements.txt && cd ..  # optional gaze
```

Check that every backend answers:

```bash
edge_bridge\.venv\Scripts\python edge_bridge\check_backends.py --llm
edge_bridge\.venv\Scripts\python edge_bridge\bridge.py --dry-run          # offline self-test (no servers needed)
edge_bridge\.venv\Scripts\python edge_bridge\bridge.py --dry-run "fire missile at the SAM"   # + one live LLM call
```

#### Measuring latency

`bench_latency.py` times each backend stage against the endpoints in `.env`, without Unity:

```bash
edge_bridge\.venv\Scripts\python edge_bridge\bench_latency.py                    # 10 runs of every enabled stage
edge_bridge\.venv\Scripts\python edge_bridge\bench_latency.py --runs 30 --json bench.json
edge_bridge\.venv\Scripts\python edge_bridge\bench_latency.py --wav cmd1.wav --wav cmd2.wav   # your own recorded commands
```

| Stage | What is timed |
|---|---|
| `stt` | WAV upload → recognized text |
| `command` | Text → LLM tool call → action ready to send (the bridge's own code path) |
| `ptt` | `stt` + `command`: push-to-talk release → action ready (Unity transport not included) |
| `tts_first` / `tts_total` | TTS request → first / last audio chunk |
| `priority_N` | Unity's target-priority LLM request (JSON schema) with N enemies + 1 missile |

It prints median, p95, min and max per stage. Disabled or unconfigured backends are skipped. Without `--wav`, the command audio is rendered once with your TTS server, so STT numbers on clean synthetic speech are optimistic. Each render is read back through STT first and re-rendered if it is misheard (`--render-tries`). The report also counts runs where the LLM replied instead of calling a tool.

#### 3. Cockpit voice lines (optional, needs TTS)

The repo ships 19 short warnings ("Pull up", "Missile launch", …) rendered with the stock Qwen3-TTS-12Hz-1.7B-CustomVoice speaker `Vivian`. To re-render them in another voice with your own TTS:

```bash
edge_bridge\.venv\Scripts\python edge_bridge\gen_warning_voice.py --list   # see the lines
edge_bridge\.venv\Scripts\python edge_bridge\gen_warning_voice.py          # -> Assets/DeltaAux/Resources/Voice/vo_*.wav
```

`VOICE_SPEAKER`, `VOICE_LANGUAGE` and `VOICE_INSTRUCT` pick the voice. The default is a neutral female style prompt. Missing clips are simply not played.

#### 4. Run

```bash
start_all.bat            # decision server (unless ENABLE_DECISION=false) + edge bridge
start_all.bat gaze       # ... + webcam gaze tracker
```

Open `deltaAuxReflexUnity/` in Unity. Run **DeltaAux → Build Flight Test Scene** once (or open `Assets/Scenes/FlightTest.unity`), then press **Play**. Hold the push-to-talk key and speak, or type a command into the bridge console:

```
> CIWS on
> switch to extreme mode, AI layer 3
> launch on the SAM
```

#### Unity configuration

Unity reads the same `.env`, through `DeltaAux.AI.DotEnv`. It looks at the process environment first, then `deltaAuxReflexUnity/.env`, then the repo-root `.env`.

| Component | Setting | Rule |
|---|---|---|
| `AIEndpoints` (target priority) | `LLM_BASE_URL` (+`/chat/completions`), `LLM_MODEL`, `LLM_API_KEY` | Falls back to the legacy `deltaAuxReflexUnity/ai_endpoints.json` |
| `NilLink` (Decision model) | `DECISION_BASE_URL`, `ENABLE_DECISION` | Applied only while the Inspector still shows the default `127.0.0.1:4300` |
| `TacticalEdgeClient` | `EDGE_WS_URL` | Applied only while the Inspector still shows the default `ws://127.0.0.1:8765` |

So an Inspector value you set on purpose always wins, and `.env` covers everything else. In a player build, put `.env` next to the executable.

### Optional third-party assets (not included)

The editor menus can use these paid / large Asset Store packages if you own them. The code finds them by reflection, so the project compiles without them:

- **Enviro 3 – Sky and Weather** → `DeltaAux → Lighting → Enviro Sky`
- **Canyon Environment** → `DeltaAux → Map → Use Canyon Map`
- **Real World Heightmaps V2** → `DeltaAux → Map Terrain From Heightmap...`

Without them, use **DeltaAux → Build Flight Test Scene** for a self-contained test scene. A scene saved with one of these packages shows missing references until you install it.

---

## Endpoint specs

### LLM — OpenAI-compatible

`POST {LLM_BASE_URL}/chat/completions` with `Authorization: Bearer {LLM_API_KEY}`.

- **Edge bridge:** `tools` + `tool_choice: "auto"`, `temperature: 0.1`. It needs **function calling**. Tools: `set_tactical_map_layer`, `configure_fbw`, `toggle_ciws`, `launch_missile` (schemas in `edge_bridge/bridge.py`).
- **Unity target priority:** `response_format: {"type": "json_schema", ...}`, `temperature: 0`. If the LLM fails or times out, priority falls back to the decision model, then to local rule scores.
- Both send `chat_template_kwargs: {"enable_thinking": false}` (Qwen-style templates). If your server rejects unknown fields, set `LLM_SEND_TEMPLATE_KWARGS=false`.

### Decision — OpenDecider UDP (`DECISION_BASE_URL=udp://host:port`)

One UTF-8 JSON datagram in, one binary datagram out (little endian):

```text
request   {"id": 7, "text": "missile inbound left, 2 km", "set": "tactical", "state": {...}}
          {"cmd": "schema", "set": "tactical"}  -> JSON {"set", "slots": [...], "questions": {...}}
          {"cmd": "ping"}                       -> JSON {"ok": true}
response  struct '<4sIBBHf'  magic b"ODR1", id u32, status u8 (0 ok, 1 bad request, 2 error),
                             reserved u8, n u16, server_ms f32
          + n × float32 in schema slot order
```

- `DECISION_MODEL` selects the model for the bundled server (`--model`).
- `DECISION_API_KEY` is **reserved**. If set, clients send it as `"key"`. The reference server ignores it, but an authenticating proxy can check it.
- Question sets live in `OpenDecider/flight_server/*_questions.json`.
- Client reference: `edge_bridge/adapters/decision.py` (Python) and `Assets/DeltaAux/Runtime/AI/NilLink.cs` (Unity).

### STT — custom HTTP server (`STT_URL`)

```text
POST STT_URL   multipart/form-data:  file=ptt.wav (16 kHz mono PCM16)  [language=ko|en]
-> {"text": "..."}  |  {"result": {"text": "..."}}  |  "..."  |  text/plain
```

A URL ending in `/audio/transcriptions` is treated as OpenAI Whisper style and also gets `model` and `response_format=json`.

### TTS — custom streaming server (`TTS_URL`)

```text
request body   {"text": "...", "language"?, "speaker"?, "instruct"?, ...TTS_EXTRA}

ws:// | wss://   send body as one JSON text frame
                 <- {"type": "start", "sample_rate": 24000, "channels": 1, "format": "pcm_s16le"}
                 <- binary PCM chunks ...
                 <- {"type": "end"} (or close; {"type": "error", "message": ...} on failure)
http(s)://       POST body as JSON -> streamed WAV, or raw PCM16 mono at TTS_HTTP_PCM_RATE
```

### Edge bridge ↔ Unity (`EDGE_WS_URL`)

JSON text frames plus binary audio frames. The full protocol is in the header of `edge_bridge/bridge.py`:

```text
Unity -> Edge   TELEMETRY {gaze_target, bci_state} · AUDIO_START / binary PCM / AUDIO_END · ACTION_RESULT
Edge -> Unity   EDGE_CONFIG · TACTICAL_ACTION {action, params, voice_cue} · TTS_START / binary audio / TTS_END
```

---

## Bring your own adapter

Each backend sits behind a small interface in `edge_bridge/adapters/base.py`:

| File | Interface | Default implementation |
|---|---|---|
| `adapters/llm.py` | `async chat(messages, tools) -> message` | `OpenAICompatLlm` |
| `adapters/stt.py` | `async transcribe(wav) -> str` | `HttpStt` |
| `adapters/tts.py` | `async stream(text, on_format, on_chunk)` | `StreamingTts` (ws / http) |
| `adapters/decision.py` | `async decide(text, state, question_set)`, `ping()` | `OpenDeciderUdp` |

To support a different server, write a class with the same method and return it from that file's `make_*()` factory. The bridge itself does not change. Disabled stages use the `Disabled*` / `Unconfigured*` classes in the same files.

## Optional hardware

- **EEG:** `BCI/deltaAuxReflex/` is PlatformIO firmware for ESP32-S3 + ADS1299. Copy `src/secrets.example.h` to `secrets.h` for Wi-Fi. `BCI/passive_bci/` estimates panic / relax / load at 10 Hz and sends them to Unity on UDP 5007. Set `BCI_DEVICE_IP`. Run `start_bci.bat mock` to try it without hardware.
- **Gaze:** `Backend_python/eyetracker/gaze_tracker_v6_headfree.py` sends screen gaze to UDP 4242, which drives "that one" in voice commands and the gaze reticle.

## Building the C++ FBW core (optional)

```bash
git clone https://github.com/godotengine/godot-cpp godotextension/godot-cpp
git -C godotextension/godot-cpp checkout 507ed9d840c01a3c5b2a39af8bb4000bfac30bf5   # version used during development
cd godotextension && scons platform=windows target=template_debug
```

The Unity client does not need this. It is kept as the reference implementation that `Tools/fbw_parity` checks the C# port against.

## Credits & Acknowledgments

`deltaAuxReflex` directly reuses the low-latency speech and homelab infrastructure originally built for **[Project_deltaAnima](https://github.com/deltaAnima/Project_deltaAnima)** alongside the **deltaAnima** team:

- **Speech-to-Text (STT) Backend:** Built and tuned by **[@Longisrealll](https://github.com/Longisrealll)** (`faster-whisper` FastAPI inference server).
- **Text-to-Speech (TTS) & Infrastructure:** Streaming `Qwen3-TTS` WebSocket backend and shared VMware ESXi 8.0 / vCenter homelab cluster co-architected with **Jay ([@jayng9663](https://github.com/jayng9663))** (Cisco SG300-28P switching and FortiGate network topology).

## Third-party notices

- Warning voice assets were pre-generated locally using Qwen3-TTS (speaker: Vivian, Apache-2.0).
- `Backend_python/eyetracker/models/`: Intel Open Model Zoo gaze / head-pose models (Apache-2.0)
- `Backend_python/eyetracker/face_landmarker.task`: Google MediaPipe Face Landmarker (Apache-2.0)
- OpenDecider models are downloaded from Hugging Face at runtime; see their model cards for licenses
- The Asset Store packages listed above are **not** redistributed

See [NOTICE](./NOTICE) for details.

## License

Licensed under the [Apache License, Version 2.0](./LICENSE).

---

Hardware, GPU placement, CPU pinning and server flags used for the demo video: **[HomeLabSetting_Justin.md](./HomeLabSetting_Justin.md)**
