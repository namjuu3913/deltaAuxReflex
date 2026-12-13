# Homelab setup used for the demo

> The exact hardware and server flags behind the deltaAuxReflex demo video.
> You do **not** need any of this to run the project; one PC plus any OpenAI-compatible endpoint works.
> Fields marked `TODO` are still to be filled in.

**Last updated:** TODO (YYYY-MM-DD)

---

## 1. Overview

```
TODO: one-line summary, e.g. "3-node ESXi cluster + 1 game PC on 10 GbE; LLM on node A, STT/TTS on node B,
decision model on the game PC's second GPU."
```

```mermaid
flowchart LR
    GAME["Game PC<br/>Unity + edge_bridge + decision server"]
    A["Node A (ESXi)<br/>LLM — SGLang"]
    B["Node B (ESXi)<br/>STT + TTS"]
    C["Node C (ESXi)<br/>TODO"]
    GAME -- "TODO GbE" --- SW["Switch TODO"]
    A --- SW
    B --- SW
    C --- SW
```

| Role | Host | Endpoint (`.env` key) | Notes |
|---|---|---|---|
| Game client + Edge bridge | Game PC | `EDGE_WS_URL` | TODO |
| Decision (OpenDecider) | TODO | `DECISION_BASE_URL` | TODO |
| LLM | TODO | `LLM_BASE_URL` | TODO |
| STT | TODO | `STT_URL` | TODO |
| TTS | TODO | `TTS_URL` | TODO |
| BCI pipeline / gaze | Game PC | UDP 5007 / 4242 | TODO |

---

## 2. Nodes

### 2.1 Game PC (bare metal)

| Item | Spec |
|---|---|
| CPU | TODO (model, cores/threads, CCD layout) |
| RAM | TODO |
| GPU 0 | TODO (renders Unity / VR) |
| GPU 1 | TODO (decision model) |
| Storage | TODO |
| NIC | TODO |
| OS | TODO |
| VR headset | TODO |
| Controls | TODO (e.g. Thrustmaster T.16000M Duo / HOSAS, KB+M) |

### 2.2 ESXi node A — TODO role

| Item | Spec |
|---|---|
| Hypervisor | ESXi TODO (build) |
| CPU | TODO |
| RAM | TODO |
| GPU(s) | TODO (model, VRAM, passthrough mode) |
| Storage | TODO (datastore type) |
| NIC | TODO |

**VMs on this host**

| VM | vCPU | RAM | GPU passthrough | OS | Purpose |
|---|---|---|---|---|---|
| TODO | TODO | TODO | TODO | TODO | TODO |

### 2.3 ESXi node B — TODO role

| Item | Spec |
|---|---|
| Hypervisor | TODO |
| CPU | TODO |
| RAM | TODO |
| GPU(s) | TODO |
| Storage | TODO |
| NIC | TODO |

| VM | vCPU | RAM | GPU passthrough | OS | Purpose |
|---|---|---|---|---|---|
| TODO | TODO | TODO | TODO | TODO | TODO |

### 2.4 ESXi node C — TODO role (remove if unused)

| Item | Spec |
|---|---|
| TODO | TODO |

---

## 3. GPU placement

| GPU | Host / VM | VRAM | Workload | Model / quantization | Typical VRAM use |
|---|---|---|---|---|---|
| TODO | Game PC | TODO | Unity + VR | — | TODO |
| TODO | Game PC | TODO | Decision server | opendecider-small, FP8 | TODO |
| TODO | Node A / VM TODO | TODO | LLM | TODO | TODO |
| TODO | Node B / VM TODO | TODO | STT | TODO | TODO |
| TODO | Node B / VM TODO | TODO | TTS | TODO | TODO |

ESXi passthrough notes:

```
TODO: DirectPath I/O / vGPU settings, pciPassthru.use64bitMMIO, pciPassthru.64bitMMIOSizeGB, hypervisor.cpuid.v0 = FALSE, ...
```

---

## 4. CPU / CCD pinning (game PC)

Goal: keep the game's render thread, the decision server and the trackers off each other's cores and caches.

| Process | Logical CPUs | Affinity mask | Priority | Why |
|---|---|---|---|---|
| Unity / game | TODO (e.g. CCD0) | TODO | Normal | TODO |
| Decision server | TODO (e.g. CCD1, 2 physical cores) | TODO | High | TODO |
| Gaze tracker | TODO | TODO | High | TODO |
| Edge bridge | TODO | TODO | Normal | TODO |
| BCI pipeline | TODO | TODO | TODO | TODO |

How it was applied:

```bat
rem TODO: e.g.
rem start "Decision server" /high /affinity <MASK> python OpenDecider\flight_server\server.py
rem or in .env:  DECISION_CPUS=TODO   DECISION_GPU=TODO
```

BIOS / OS settings:

```
TODO: SMT on/off, power plan, Game Mode, HAGS, core parking, PBO / curve optimizer, ...
```

---

## 5. Servers and launch flags

### 5.1 LLM — SGLang

| Item | Value |
|---|---|
| Model | TODO (Hugging Face id / quantization) |
| SGLang version | TODO |
| Image | TODO (e.g. `lmsysorg/sglang:TODO`) |
| Tensor parallel | TODO |
| Context length | TODO |
| Tool-call parser | TODO |

```bash
# TODO: paste the exact command
docker run -d --name sglang-llm \
  --gpus '"device=TODO"' \
  --shm-size TODO \
  --ipc=host \
  -p TODO:30000 \
  -v TODO:/root/.cache/huggingface \
  -e HF_TOKEN=${HF_TOKEN} \
  lmsysorg/sglang:TODO \
  python3 -m sglang.launch_server \
    --model-path TODO \
    --host 0.0.0.0 --port 30000 \
    --tp TODO \
    --context-length TODO \
    --mem-fraction-static TODO \
    --tool-call-parser TODO \
    --served-model-name TODO \
    TODO_OTHER_FLAGS
```

Matching `.env`:

```ini
LLM_BASE_URL=http://<node-a>:30000/v1
LLM_MODEL=TODO
LLM_ENABLE_THINKING=false
```

### 5.2 Decision server — OpenDecider

```bash
# TODO: exact command / flags (--quant, --small-buckets, --keepwarm-ms, ...)
python OpenDecider/flight_server/server.py --gpu TODO --cpus TODO
```

| Item | Value |
|---|---|
| Model | TODO |
| Quantization | TODO (fp8 / bf16) |
| Measured latency | TODO ms per tactical query (p50 / p95) |

### 5.3 STT

```bash
# TODO: image / command
docker run -d --name stt TODO
```

| Item | Value |
|---|---|
| Engine / model | TODO |
| Endpoint | TODO (`/uploadFile`, `/audio/transcriptions`, ...) |
| Measured latency | TODO |

### 5.4 TTS

```bash
# TODO: image / command
docker run -d --name tts TODO
```

| Item | Value |
|---|---|
| Engine / model | TODO |
| Transport | TODO (ws / http) |
| Voice | TODO |
| Time to first audio | TODO |

### 5.5 docker-compose (optional)

```yaml
# TODO: paste docker-compose.yml if used
services:
  llm:
    image: TODO
  stt:
    image: TODO
  tts:
    image: TODO
```

---

## 6. Network

| Item | Value |
|---|---|
| Switch | TODO |
| Link speeds | TODO |
| VLANs / subnets | TODO (use placeholders, not real addresses) |
| Jumbo frames | TODO |
| Firewall rules opened | TODO (TCP 30000, 8000, ..., UDP 4300) |

---

## 7. Measured end-to-end latency

| Path | p50 | p95 | Notes |
|---|---|---|---|
| PTT release → STT text | TODO | TODO | |
| STT text → TACTICAL_ACTION in Unity | TODO | TODO | |
| Action → first TTS audio | TODO | TODO | |
| Missile threat → decision result | TODO | TODO | |
| LLM target priority | TODO | TODO | |

---

## 8. Known issues / tuning notes

- TODO
