# Passive BCI 파이프라인

ESP32-S3 + ADS1299(OpenBCI Cyton + WiFi Shield 방식)의 이마 EEG에서 **panic(패닉) · relax(방심) · load(인지 부하)** 를
실시간(10 Hz)으로 추정하고, AI 개입의 **근거(override)** 와 함께 게임으로 보낸다.
GUI는 별도 프로세스 (꺼져도 파이프라인 · 게임 출력은 계속).

## 실행

```
start_bci.bat            파이프라인(실제 보드) + GUI
start_bci.bat mock       가상 신호 + GUI (하드웨어 없이)
start_bci.bat nogui      파이프라인만

.venv\Scripts\python.exe run_pipeline.py [--source mock|cyton_wifi|replay|raw_udp] [--mock-mode calm|relax|focus|panic|frown]
                                         [--replay session_logs\bci_..._raw.csv] [--calibrate] [--duration s] [--no-record]
.venv\Scripts\python.exe run_gui.py      (파이프라인이 없으면 [Start pipeline])
.venv\Scripts\python.exe tests\test_pipeline_mock.py [seed]
```

- 전용 가상환경 `.venv` (Python 3.12, `requirements.txt`: numpy scipy pyyaml brainflow==5.24.0 pyqtgraph PySide6).
- **OpenBCI GUI는 끌 것** — ESP32는 TCP 클라이언트를 하나만 받는다.
- 처음 실행 시 Windows 방화벽이 TCP 6677 수신 허용을 물으면 허용 (막히면 ESP32 시리얼에 `connect FAILED`).

## 사용 순서

1. 전극 부착 (Ag/AgCl 젤 스티커: 알코올로 닦고 말린 뒤, 새 스티커) → **2~5분 안정화**
2. `start_bci.bat` → GUI 파형이 모두 초록(ok)이고 Fp1 외에 큰 출렁임이 없을 때
3. **Baseline Calibration (10 s)** — 손 떼고, 턱 · 이마 힘 빼고, 평소처럼 깜빡임
   - 깨끗한 갱신이 50% 미만이면 거부되고 이유가 표시됨 → 다시
4. "calibrated" 표시 후에만 게임에 반영되고 오버라이드 근거가 생긴다

## 구조

```
config.yaml                 채널 · 필터 · 게이팅 · 상태 · 출력 설정 전부 (GUI [Save config]가 다시 씀)
run_pipeline.py / run_gui.py
passive_bci/
  config.py                 yaml 로드 · 저장 · 실행 중 변경 (구조 변경 시 DSP/소스 재구성)
  types.py                  EEGChunk · BandPowers · GateStatus · OverrideBasis · StateEstimate
  ingest/                   EEGSource 추상 인터페이스
    cyton_wifi.py           BrainFlow CYTON_WIFI_BOARD (기본) — 접속 후 ~6(250 Hz) + 채널 설정 재적용
    mock.py                 가상 신호 (calm/relax/focus/panic/frown, 깜빡임, 느린 변동)
    replay.py               *_raw.csv 재생
    raw_packet.py           33바이트 패킷 직접 파싱 + UDP (펌웨어를 UDP로 바꿀 때)
  dsp/                      링 버퍼 · 스트리밍 필터(1~30 Hz + 60 Hz 노치) · 밴드파워 · 채널 품질
  gating/                   fp1_artifact(깜빡임) · emg(근전도) · imu(HMD 각속도, 훅) · GateManager
  state/                    features(역할 기반 특징) · baseline(캘리브레이션) · estimator(점수 · 라벨 · 근거)
  output/udp_json.py        상태 JSON 송신 (대상 목록: godot 5007, ue5 5009 꺼짐)
  telemetry.py              GUI ↔ 핵심 (5011 / 5012)
  recorder.py               session_logs/bci_<시각>_raw.csv · _state.csv · _meta.json
gui/main_window.py          PyQtGraph GUI
tests/test_pipeline_mock.py 가상 신호 전체 시험
```

## 채널 (config.yaml `channels`)

| index | 이름 | role | 용도 |
|---|---|---|---|
| 1 | F3 | frontal_left | 긴장 · 패닉, 알파 비대칭 |
| 2 | F4 | frontal_right | 〃 |
| 3 | Fz | frontal_mid | 인지 부하 (세타) |
| 4 | Fp1 | artifact | 깜빡임 · 근전도 게이팅 전용 (상태 계산 제외) |
| 5~8 | C3 · Cz · C4 · Pz | none | `enabled: false` — 켜고 role을 주면 바로 합류 |

코드는 채널 번호가 아니라 **role**로 찾는다. 새 역할(정수리 등)의 특징은 `state/features.py`에 추가.

보드: 게인 ×24, `reference: SRB1`(SRB1 On / SRB2 Off), Bias On. `reference: SRB2`로 바꾸면 OpenBCI 기본 배치.

## 처리

1. **필터**: 1~30 Hz 밴드패스(4차) + 60 Hz 노치 (상태 유지 스트리밍). 근전도용 30~95 Hz 경로 따로.
2. **밴드파워**: 2초 창 · 1초 세그먼트(50% 겹침) 평균. θ 4-8, α 8-12, low-β 13-20 Hz. 다음 세그먼트는 제외:
   - Fp1 피크-피크 > 유효 임계값 × 1.6 (깜빡임)
   - 상태 채널 피크-피크 > 250 µV (움직임 · 접촉)
   - 상태 채널 EMG RMS > 임계값 (찡그림)
   - 깨끗한 세그먼트가 없으면 그 갱신은 동결 (`artifact_window`)
3. **게이트** (막히면 점수 동결):
   - `fp1_spike`: 0.25초 피크-피크 > max(150 µV, 2.5 × 평소 중앙값), 0.5초 유지
   - `emg`: 30~95 Hz RMS > max(10 µV, 2 × 채널별 평소 중앙값), 1초 유지
   - `imu_rotation`: HMD 각속도 > 60 °/s (훅, 꺼짐)
4. **품질**: railed(포화 5% 이상) · flat · noisy(필터 후 RMS > 60 µV) · off
5. **특징** (ln 파워): low_beta, beta_alpha, withdrawal(= ln α_F3 − ln α_F4), alpha, theta_mid, theta_alpha
6. **기준값**: 캘리브레이션 중 깨끗한 갱신만 모아 중앙값 · 표준편차. 표준편차는 전형값 0.4와 20초 분량 가중으로 섞음
   (10초로는 느린 변동을 과소추정 → 평소 출렁임이 패닉처럼 보이는 문제). 캘리브레이션 전에는 최근 60초 임시 기준(`calibrated=false`).
   실제 보드 기준은 `baseline.json`, mock/replay 기준은 `baseline_mock.json` 등으로 분리 (섞이지 않게).
7. **점수**: sigmoid(gain × (Σ w·z / Σ|w| − offset)), EMA 0.2
   - panic = low_beta 0.5 + beta_alpha 0.3 + withdrawal 0.2
   - relax = alpha 0.6 − low_beta 0.4
   - load = theta_mid 0.6 + theta_alpha 0.4
8. **라벨** (게임 Bio-FSM 호환): PANIC (0.70 켜짐 / 0.55 꺼짐) > FOCUS (load 0.60 / 0.45) > CALM, **1초 이상 유지돼야 전환**.
9. **오버라이드 근거**: panic ≥ 0.70이 **1.5초** 지속 + 캘리브레이션 + 상태 채널 ok + **마지막 근전도 후 3초** → `eligible`.
   확인 후 **5초 래치**(`latched`). 근거 문장(영어)은 게임 로그 · NIL/LLM 문장에 그대로 들어감.
10. **soft readiness**: 빠른 평활(0.5) panic을 0.4~0.7 구간에서 0~1로 — 유지 조건 없이 약 0.6초 지연 (게임 L3 레이어용).

## 출력 형식

UDP JSON (기본 127.0.0.1:5007, 10 Hz):

```json
{"v":1,"t":1795822882.01,"seq":49,"panic":0.81,"relax":0.12,"load":0.40,"label":"PANIC",
 "gated":false,"gate_reasons":[],"calibrated":true,
 "quality":{"F3":"ok","F4":"ok","Fz":"ok","Fp1":"ok","C3":"off","Cz":"off","C4":"off","Pz":"off"},
 "emg":0.23,
 "override":{"eligible":true,"level":0.81,"held_s":2.3,"latched":false,"latch_left_s":0.0,
             "reason":"pilot EEG panic 0.81 above 0.70 for 2.3 s (calibrated, signal ok)"},
 "soft":{"readiness":1.0,"panic_fast":0.86}}
```

근거가 없을 때의 reason 예: `EEG not usable for override: no calibrated baseline`, `signal F4 noisy`,
`muscle artifact (EMG) 0.3 s ago, needs 3 s clear`, 동결 중이면 뒤에 `[held: fp1_spike, emg]`.

## 실측 지연 (가상 신호, 계단 변화)

| 지표 | 지연 |
|---|---|
| soft readiness ≥ 0.5 | 약 0.6초 |
| panic 점수 ≥ 0.7 | 약 1.1초 |
| PANIC 라벨 | 약 2.1초 |
| 오버라이드 근거 | 약 2.5초 |
| 근거 해제 (패닉 끝난 뒤, 래치 포함) | 약 6.7초 |

실제로는 뇌의 반응 시간 · 아티팩트 동결이 더해진다 → EEG는 "준비"와 "근거"로, 즉각 판단은 행동 신호(게임 L4)로.

## GUI

- 채널별 실시간 파형 (품질 색), On/Off, RMS · Railed % · EMG 현재/임계값
- panic / relax / load / muscle 게이지, 라벨, 오버라이드 근거 · soft readiness, 게이트 상태(Fp1 피크-피크 / 임계값 / 깨끗한 세그먼트)
- 60초 상태 그래프, 채널별 θ/α/β 막대
- 슬라이더: Fp1 게이트 · EMG · 세그먼트 · noisy · EMA · 라벨 임계값 · 라벨 유지 · 오버라이드(임계값 · 유지 · 래치) · soft 범위 → 즉시 반영, **[Save config]** 로 저장
- Baseline Calibration 버튼 · 진행률 · 결과, 소스 전환(보드 / mock), mock 모드

## 시험 결과 요약

- 가상 신호: calm / panic / focus / relax 구분, **찡그림 반복 시 PANIC · 오버라이드 0회** (8 시드).
- 실제 보드: 250 Hz 안정 수신. 전극 · 기준 접촉이 나쁘면 noisy로 표시하고 캘리브레이션을 거부함을 확인.
- 남은 과제: 실제 사람 데이터로 가중치 · 임계값 조정, 근전도 임계값 실측, VR(IMU 게이트 연결 · 양극 배치 시험).
