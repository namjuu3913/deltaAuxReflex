# Homelab setup used for the demo

> The hardware and server settings behind the deltaAuxReflex demo video.
> You do **not** need any of this to run the project. One PC plus any OpenAI-compatible endpoint is enough.
> Addresses, hostnames and account names are masked (`<INTERNAL_ENDPOINT>`, `127.0.0.1`). Backend latency is in [section 8](#8-measured-latency). Screenshots of each node are in [section 7](#7-screenshots).
>
> Co-architected with **Jay ([@jayng9663](https://github.com/jayng9663))** across our shared multi-node VMware ESXi 8.0 / vCenter homelab cluster, with STT backend contributions by **[@Longisrealll](https://github.com/Longisrealll)**.

**Last updated:** 2026-12-13

---

## 1. Overview

Three machines on one LAN: a Windows game PC that also runs the small decision model, and two ESXi 8.0 hosts that each give one VM a passthrough GPU.

```mermaid
flowchart LR
    GAME["Game client + Decision node (Windows)<br/>Ryzen 9 7900X · RTX 4080 SUPER + RTX 5060<br/>Unity · edge_bridge · OpenDecider"]
    LLM["Main LLM node (ESXi 8.0 VM)<br/>Ryzen 9 9900X · RTX 5090<br/>SGLang · Qwen4-35B-A3B NVFP4"]
    SPEECH["STT / TTS node (ESXi 8.0 VM)<br/>Ryzen 9 9950X · RTX 3090<br/>faster-whisper · Qwen3-TTS (Docker)"]
    BCI["EEG headrest<br/>ADS1299 + ESP32-S3"]
    GAME -- "LLM_BASE_URL (HTTP)" --> LLM
    GAME -- "STT_URL (HTTP) / TTS_URL (WebSocket)" --> SPEECH
    BCI -- "Wi-Fi" --> GAME
```

| Role | Host | Endpoint (`.env` key) | Notes |
|---|---|---|---|
| Game client, Edge bridge | Game PC | `EDGE_WS_URL=ws://127.0.0.1:8765` | Unity and the bridge on the same machine |
| Decision (OpenDecider) | Game PC, RTX 5060 | `DECISION_BASE_URL=udp://127.0.0.1:4300` | Local UDP, no network hop |
| LLM | Main LLM node | `LLM_BASE_URL=http://<INTERNAL_ENDPOINT>:30000/v1` | SGLang, OpenAI-compatible |
| STT | STT / TTS node | `STT_URL=http://<INTERNAL_ENDPOINT>:8000/uploadFile` | faster-whisper behind a small FastAPI app |
| TTS | STT / TTS node | `TTS_URL=ws://<INTERNAL_ENDPOINT>:8765` | Qwen3-TTS streaming WebSocket server |
| BCI pipeline, gaze | Game PC | UDP 5007 / 4242 (localhost) | |

---

## 2. Nodes

### 2.1 Game client & Decision node (Windows PC, bare metal)

| Item | Spec |
|---|---|
| CPU | AMD Ryzen 9 7900X (12C/24T, 2 CCDs, boost 5.7 GHz) |
| RAM | 48 GB DDR5 |
| GPU 0 (`nvidia-smi` 0) | NVIDIA RTX 4080 SUPER **32 GB** (modified aftermarket card with blower cooler; retail is 16 GB), PCIe bus `01:00.0`, 320 W cap, display output. Unity URP client and VR rendering |
| GPU 1 (`nvidia-smi` 1) | NVIDIA RTX 5060 8 GB, PCIe bus `05:00.0`, 155 W cap, no display. `OpenDecider` (4B) FP8 decision inference |
| iGPU | AMD Radeon Graphics (on-die, unused) |
| Driver | NVIDIA 621.24, CUDA 13.5 (WDDM) |
| VR headset | Meta Quest 3 (PC VR, OpenXR; shows up as "Meta Virtual Monitor") |
| Controls | Dual Thrustmaster T.16000M (HOSAS), keyboard + mouse |
| OS | Windows 11 Home 26H2 (build 26300) |


### 2.2 Main LLM node (ESXi 8.0 VM)

| Item | Spec |
|---|---|
| Host CPU | AMD Ryzen 9 9900X (12C/24T, 2 CCDs × 6 cores), VM pinned to `CCD1` |
| vCPU | 12 (all 12 threads of `CCD1`). Manual topology: 12 sockets × 1 core, 1 thread per core, 1 NUMA node |
| RAM | 40 GB |
| Disk | 300 GB, VMware Paravirtual SCSI |
| OS | Ubuntu |
| GPU | NVIDIA RTX 5090 32 GB (GB202), PCIe passthrough, 600 W cap |
| Driver | NVIDIA 595.112.07, CUDA 13.2 (Linux) |
| Model | `Qwen4-35B-A3B-Uncensored-NVFP4` (NVFP4, 4-bit) |
| Serving | SGLang (Docker), OpenAI-compatible `/v1` |
| VRAM in use | about 30 GB of 32 GB (SGLang scheduler ≈ 29.8 GB, mostly preallocated KV cache) |

### 2.3 STT / TTS node (ESXi 8.0 VM)

| Item | Spec |
|---|---|
| Host CPU | AMD Ryzen 9 9950X (16C/32T, 2 CCDs × 8 cores), VM pinned to `CCD1` |
| vCPU | 16 (all 16 threads of `CCD1`). 1 socket × 16 cores, 1 thread per core, 1 NUMA node |
| RAM | 24 GB |
| Disk | 512 GB, VMware Paravirtual SCSI |
| OS | Ubuntu |
| GPU | NVIDIA RTX 3090 24 GB (GA102), PCIe passthrough, 390 W cap |
| Driver | NVIDIA 595.112.07, CUDA 13.2 (Linux) |
| STT | faster-whisper (Docker, FastAPI/uvicorn, port 8000) |
| TTS | Qwen3-TTS 12Hz 1.7B CustomVoice, fine-tuned voice (Docker, WebSocket, port 8765) |

This GPU is shared by several containers. Snapshot while idle, about 16.8 GB of 24 GB in use:

| Process | VRAM |
|---|---|
| Qwen3-TTS | ≈ 4.5 GB |
| Python services (STT and others) | ≈ 5.2 GB + 4.1 GB |
| `text-embeddings-router` × 2 (embedding + reranker) | ≈ 1.4 GB + 1.5 GB |

### 2.4 BCI hardware (experimental)

| Item | Spec |
|---|---|
| Sensor | 8-channel EEG, TI ADS1299 analog front end |
| MCU | ESP32-S3, emulates the OpenBCI Cyton Wi-Fi Shield protocol (250 Hz) |
| Mounting | Electrodes integrated into the VR seat headrest |
| Software | `BCI/deltaAuxReflex` firmware → `BCI/passive_bci` (panic / relax / load at 10 Hz) → Unity UDP 5007 |

---

## 3. GPU placement

| GPU | Host | VRAM | Workload | Model / precision |
|---|---|---|---|---|
| RTX 4080 SUPER (32 GB mod) | Game PC (bare metal) | 32 GB | Unity URP + Quest 3 | — |
| RTX 5060 | Game PC (bare metal) | 8 GB | Decision server | OpenDecider-small (4B), FP8 |
| RTX 5090 | Main LLM VM (ESXi, passthrough) | 32 GB | LLM | Qwen4-35B-A3B, NVFP4 |
| RTX 3090 | STT/TTS VM (ESXi, passthrough) | 24 GB | STT + TTS + embeddings | faster-whisper, Qwen3-TTS 1.7B |

Each ESXi host passes exactly one GPU through to one VM (DirectPath I/O, device `0000:01:00.0` on both hosts). Enabled 64-bit MMIO (`pciPassthru.use64bitMMIO="TRUE"`) for >16GB GPU BAR passthrough.

---

## 4. CPU / CCD pinning

Each ESXi VM is pinned to `CCD1` of its host, so inference threads stay on one CCD and its L3 cache. The vCPU count equals the thread count of that CCD, and each VM is a single NUMA node:

| VM | Host CPU | CCD1 | vCPU | Topology |
|---|---|---|---|---|
| Main LLM | Ryzen 9 9900X | 6 cores / 12 threads | 12 | Manual, 12 sockets × 1 core |
| STT / TTS | Ryzen 9 9950X | 8 cores / 16 threads | 16 | Assigned at power on, 1 socket × 16 cores |

On the game PC (Ryzen 9 7900X), the game and the latency-sensitive helpers are kept on separate cores:

| Process | Logical CPUs | Affinity mask | Priority |
|---|---|---|---|
| Unity / game | 0–11 (CCD0) | `0xFFF` | Normal |
| Gaze tracker | 12–19 (CCD1) | `0xFF000` | High |
| Decision server | 20–23 (CCD1, 2 physical cores) | `0xF00000` | High |

```ini
# .env on the game PC
DECISION_GPU=1        # RTX 5060 (nvidia-smi / PCI order)
DECISION_CPUS=20-23
```

```bat
start "Decision server" /high /affinity F00000 python OpenDecider\flight_server\server.py
start "Gaze tracker"    /high /affinity FF000  python Backend_python\eyetracker\gaze_tracker_v6_headfree.py
```

The decision server also keeps the RTX 5060 warm (`--keepwarm-ms 100`). Without it, the card drops into a power-saving state after about 0.4 s idle, and the next query takes about 70 ms longer.

---

## 5. Servers and launch commands

### 5.1 LLM (SGLang)

| Item | Value |
|---|---|
| Model | [`stien95/Qwen4-35B-A3B-Uncensored-NVFP4`](https://huggingface.co/stien95/Qwen4-35B-A3B-Uncensored-NVFP4) (35B MoE, about 3B active, NVFP4 4-bit) |
| Runtime | SGLang, `lmsysorg/sglang:qwen4` Docker image, plus a local patch for the model file |
| GPU | RTX 5090 32 GB, tensor parallel 1 |
| Context | 131072 tokens by default (262144 tested), up to 16 concurrent requests |
| VRAM | `--mem-fraction-static 0.90`, which is why the GPU shows about 30 GB in use |

`run.sh` used for the demo. The local patch path is generalized as `<LOCAL_PATCH_DIR>`:

```bash
#!/usr/bin/env bash
# Launch Qwen4-35B-A3B-Uncensored-NVFP4 on SGLang (RTX 5090 / NVFP4)
# Usage: ./run.sh [TOKENS]   e.g. ./run.sh 262144   (default 131072)
set -euo pipefail
TOKENS=${1:-131072}

docker rm -f sglang-qwen4 >/dev/null 2>&1 || true
docker run -d --name sglang-qwen4 --gpus all --shm-size 16g --ipc=host -p 30000:30000 \
  -v "$HOME/.cache/huggingface:/root/.cache/huggingface" \
  -v "<LOCAL_PATCH_DIR>/qwen4_exp.py:/sgl-workspace/sglang/python/sglang/srt/models/qwen4_exp.py:ro" \
  lmsysorg/sglang:qwen4 \
  python3 -m sglang.launch_server --model-path stien95/Qwen4-35B-A3B-Uncensored-NVFP4 \
    --trust-remote-code --tp 1 --qsa-indexer-dtype fp8_e4m3 \
    --linear-attn-prefill-backend flashinfer --linear-attn-decode-backend flashinfer \
    --mamba-ssm-dtype bfloat16 --ple-offload-embedding \
    --mem-fraction-static "${MEM_FRAC:-0.90}" --max-total-tokens "$TOKENS" --context-length "$TOKENS" \
    --max-running-requests 16 --chunked-prefill-size "${CHUNK:-2048}" --cuda-graph-backend-prefill disabled \
    --reasoning-parser qwen4 --tool-call-parser qwen4 --host 0.0.0.0 --port 30000
```

| Flag | Purpose |
|---|---|
| `-v …/qwen4_exp.py:…:ro` | Mounts a locally patched model file over the one in the image (read-only) |
| `--qsa-indexer-dtype fp8_e4m3` | Keeps the sparse-attention indexer in FP8 to save VRAM |
| `--linear-attn-*-backend flashinfer` | FlashInfer kernels for the linear-attention layers, prefill and decode |
| `--mamba-ssm-dtype bfloat16` | State-space layer state kept in BF16 |
| `--ple-offload-embedding` | Offloads the per-layer embedding tables from VRAM |
| `--mem-fraction-static` / `MEM_FRAC` | Share of VRAM for weights + KV cache (default 0.90) |
| `--max-total-tokens`, `--context-length` | Both set from the `TOKENS` argument |
| `--chunked-prefill-size` / `CHUNK` | Prefill chunk size (default 2048) |
| `--cuda-graph-backend-prefill disabled` | No CUDA graphs for prefill; decode still uses them |
| `--reasoning-parser qwen4`, `--tool-call-parser qwen4` | Splits thinking from the answer and returns OpenAI-style `tool_calls` |

There is no `--served-model-name`, so the API model name is the model path:

```ini
LLM_BASE_URL=http://<INTERNAL_ENDPOINT>:30000/v1
LLM_MODEL=stien95/Qwen4-35B-A3B-Uncensored-NVFP4
LLM_ENABLE_THINKING=false
```

### 5.2 Decision server (OpenDecider, game PC)

```bat
python OpenDecider\flight_server\server.py --gpu 1 --cpus 20-23 --port 4300
```

| Item | Value |
|---|---|
| Model | `manjunathshiva/opendecider-small` (4B) |
| Quantization | FP8 (e4m3 weights, dynamic activations), CUDA graphs per input-length bucket |
| Latency | about 50–100 ms per tactical query |

### 5.3 STT (faster-whisper)

Run with Docker Compose. The container serves a FastAPI app:

```bash
# service command inside the container
uvicorn STT_api_calls:app --host 0.0.0.0 --port 8000
# volume: <WHISPER_MODEL_DIR>:/root/.cache/whisper     port: 8000:8000
```

```ini
STT_URL=http://<INTERNAL_ENDPOINT>:8000/uploadFile
```

### 5.4 TTS (Qwen3-TTS, streaming WebSocket)

Fine-tuned voice used for the radio:

```bash
docker run --rm --gpus all -p 8765:8765 \
  -e QWEN_TTS_WEBSOCKET=1 \
  -v <FINETUNE_OUTPUT_DIR>/checkpoint-epoch-2:/models/checkpoint-epoch-2 \
  -e QWEN_TTS_MODEL=/models/checkpoint-epoch-2 \
  qwen3-tts:latest
```

Stock model with built-in speakers (used once to render the `Vivian` warning lines):

```bash
docker run -d --rm --gpus all -p 8765:8765 \
  -e QWEN_TTS_WEBSOCKET=1 \
  qwen3-tts:latest            # image default: Qwen/Qwen3-TTS-12Hz-1.7B-CustomVoice
```

Image defaults: `QWEN_TTS_WEBSOCKET_HOST=0.0.0.0`, `QWEN_TTS_WEBSOCKET_PORT=8765`, `QWEN_TTS_DEVICE=cuda:0`, `QWEN_TTS_ATTN=sdpa`. Its built-in edge forwarding is disabled in this setup.

```ini
TTS_URL=ws://<INTERNAL_ENDPOINT>:8765
TTS_SPEAKER=<FINETUNED_SPEAKER>     # or Vivian with the stock model
```

---

## 6. Network

| Item | Value |
|---|---|
| Topology | Single LAN. All services are reached by internal address, with nothing exposed to the internet |
| Ports used | TCP 30000 (LLM), 8000 (STT), 8765 (TTS, Edge bridge), UDP 4300 (decision), 4242 / 5007 (local) |
| Physical | Wired Cat6e Ethernet LAN (1Gbps), Cisco SG300-28P managed switch |

---

## 7. Screenshots

Captured on 2026-12-13. Shell prompts, VM names and network names are cropped or masked.

| Node | Hardware | CPU topology | GPU |
|---|---|---|---|
| Game PC | ![Game PC](docs/image_namjuu/Desktop_spec.png) | — | (in the same image) |
| Main LLM VM | ![LLM VM](docs/image_namjuu/ESXi1_spec.png) | ![LLM VM CPU](docs/image_namjuu/ESXi1_CPU.png) | ![LLM VM GPU](docs/image_namjuu/ESXi1_nsmi.png) |
| STT / TTS VM | ![Speech VM](docs/image_namjuu/ESXi2_spec.png) | ![Speech VM CPU](docs/image_namjuu/ESXi2_CPU.png) | ![Speech VM GPU](docs/image_namjuu/ESXi2_nsmi.png) |

---

## 8. Measured latency

Backend latency measured with `edge_bridge/bench_latency.py` on 2026-12-13, from the game PC to the LAN servers in this document: 30 measured runs per stage after 2 warm-up runs. All values are in milliseconds.

| Path | Median | p95 | Min | Max | Notes |
|---|---|---|---|---|---|
| STT (WAV upload → text) | 208 | 218 | 200 | 223 | faster-whisper on the RTX 3090 |
| Text → action ready (LLM tool call) | 211 | 280 | 202 | 283 | Qwen4-35B-A3B NVFP4 on the RTX 5090, thinking off |
| **PTT release → action ready** | **423** | **487** | 406 | 489 | STT + LLM tool call |
| **Action → first TTS audio** | **203** | **212** | 199 | 214 | Qwen3-TTS streaming WebSocket, fine-tuned voice |
| Full TTS line (≈ 2 s of speech) | 1326 | 1992 | 941 | 2000 | Request → last audio chunk |
| **LLM target priority**, 2 enemies + 1 missile | **407** | 451 | 366 | 461 | JSON-schema response, `max_tokens` 160 |
| **LLM target priority**, 4 enemies + 1 missile | **469** | 506 | 356 | 506 | |
| **LLM target priority**, 8 enemies + 1 missile | **556** | 573 | 438 | 655 | |
| Missile threat → decision result | 50–100 | — | — | — | OpenDecider-small FP8 on the RTX 5060. Not measured by `bench_latency.py` |

How to read these numbers:

- **Speech input was synthetic.** The command audio was rendered with the TTS server, not recorded from a microphone. Clean synthetic speech makes the STT figures optimistic.
- **Each synthetic clip is checked first.** A render that STT does not read back as the original text is re-rendered. In this run, the first render of "Turn on CIWS." was heard as "Turn on CI DUES." and was replaced. Every measured command produced a tool call.
- **"Action ready" stops at the edge bridge.** The WebSocket hop to Unity on the same PC (localhost) is not included.
- **Target priority:** all 90 requests returned valid JSON in this run. Earlier runs had about 1 failed parse in 90 requests, seen only when tool-call requests and JSON-schema requests were mixed on the same server. The cause is not confirmed yet.

Why the check exists: an earlier run reused one render of "Turn on CIWS." that STT heard as "Turn on SIG iDewey S.". The LLM could not map that to a tool and answered "Say again." on every run with that clip. Acronyms like CIWS are also a likely STT weak spot with real voices.
