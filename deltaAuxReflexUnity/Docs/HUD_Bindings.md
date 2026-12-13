# HUD 요소별 데이터 바인딩 — Godot → Unity 전방위 디스플레이 콕핏

Godot `delta-aux-reflex/hud/`(hud.gd · hud_center.gd · target_markers.gd · aim_hex.gd · gaze_reticle.gd · hud_map.gd · hud_wave.gd)와
`player.gd`의 `_build_*_text`를 분석한 결과다. Unity는 `TacticalHud`가 같은 그리기 코드로 다음 배치 중 하나에 그린다.

- **Collimated**: Godot와 같은 단일 50 m 시준 HUD
- **Cockpit**: `CockpitDisplay` 사용. 모든 UI가 360° 전방위 모니터 위에만 뜬다 (계기 창 3개 + AR 층)

배치 열의 약어:

| 약어 | 위치 |
|---|---|
| C | 모니터 정면 중앙 HUD (실제 각도 1:1, AR 앞면에 함께) |
| L | 좌측 패널 (−22°, 씬 편집 패널 또는 런타임 창) |
| R | 우측 패널 (+22°, 씬 편집 패널 또는 런타임 창) |
| AR | 모니터 AR 층. 기체 고정 큐브 6면 텍스처를 방향으로 샘플 → 모니터 위 실제 방향 |
| MON | 파노라마 모니터 셰이더 |

## 1. Godot에 있던 요소

| 요소 | Godot 출처 | 데이터 (Unity 바인딩) | 배치 |
|---|---|---|---|
| 곡선 피치 테이프와 육각 포인터 | hud_center `_draw_pitch_tape` ← `hud.update_attitude` | 씬 HUD에서는 **모니터 셰이더가 같은 스타일로 2줄**(기수 좌우 31.7°)을 그림: 구를 두르는 밴드(극점에서 모이지 않음) — 척추 + 안쪽 눈금(2° · 10°) + 10°마다 숫자, 머리 위를 넘어 등 뒤까지(180 - θ 표시), 늘 실제 수직 + 현재 피치 마름모 포인터 (메인 패널에 가려지지 않음) | MON |
| 이중 헤딩 레일 | hud_center `_draw_heading_rail` | 씬 HUD에서는 **모니터 셰이더가 같은 스타일로 1줄**: 이중 선 + 기수 쪽으로 기운 5° 눈금 + 10°마다 숫자(N E S W), 늘 실제 수평에 고정, 좌우 피치 밴드 바깥쪽(밴드에서 시작해 옆 · 뒤로, 밴드 사이 앞쪽은 비움) | MON |
| 롤 링 (초록 수평 눈금) | hud_center `_draw_ring` | `right.y`, `up.y` → roll | C |
| 상단 오각형과 벌집 육각형 | hud_center `_draw_top_side` · `_draw_top_center` | 장식이며 데이터 없음 | C |
| 십자선: 고도 · 속도 · MAX | hud_center `_draw_crosshair` ← `set_crosshair_status` | `ShipFlight.Speed`, `EffectiveSpeedLimit`. 고도는 `----`(지형 없음) | C |
| 십자선: 미사일 6칸 | `_draw_missile_slots` | `ShipWeapons.MissileSlotStates()` | C |
| 십자선: 발칸 열 · 과열 게이지 | `_draw_vgauge` | `GunHeat`, `GunOverheatLeft` | C |
| 십자선: 라이플 잔탄 · 재장전 게이지 | `_draw_vgauge` | `RifleAmmo`, `RifleReloadLeft` | C |
| 십자선: AI 상태 선 (OFF/AUTO/ASSIST/EVADE) | `_ai_color` | `TacticalAssistBridge.aiEnabled` · `IsEvading` · `EffectiveAuthority`, `ShipFlight.IsAiBoosting` | C |
| SYS 문구 | player `_build_crosshair_status` | `ShipTargeting`(락온 · 스캔 · 미사일 락 · 시선), `TargetPriority`, `AiOverrideStatus.Text` | C |
| 경보 화살표 4개 | hud_center `_draw_warning_arrow` ← `set_threat` | 위협 방향: IRST이면서 threatRange 안, 또는 나를 노리는 미사일 | AR — 기수 링 + 실제 방위 화살표 |
| 적 ▽ (사거리 안/밖 · 교전 · 락온 · 거리) | target_markers `_draw_enemy` | `Targetable.All`, `IsIrstTracked`, `LockRange`, `EnemyBot.Engaged` | AR |
| 적 미사일 △ (내게 오는 것은 빨강 깜빡임) | target_markers `_draw_missile` | `HomingMissile.target` | AR |
| 미사일 락온 괄호와 M번호 | `_draw_missile_lock` | `ShipTargeting.MissileLocks` | AR |
| AI 우선순위 P1 · P2 | target_markers | `TargetPriority.RankOf` | AR |
| 조준 X자 (탐색 · 리드 · 미사일 락온) | aim_hex · gaze_reticle `draw_x` | `LockHeld`, `LockTarget`, `HasLead` · `LeadPoint` | AR |
| 시선 Y자 레티클 (HMD · HMD LOCK) | gaze_reticle | `GazeTracker.AimDirection` · `GazeDirection` · `IsSnapped` | AR |
| 원형 3D 맵 | hud_map ← `update_map_contacts` · `set_map_range` | IRST 접촉의 기체 기준 위치, `irstRange` | R |
| BRAINWAVE (상태 · 파형 · VAD) | hud.gd `update_brainwave` · `_vad` + hud_wave | `ShipFlight.Bio`, `bioVad` | L |
| MAIN CONSOLE (상태 3줄과 로그) | player `_build_status_text`, `update_console_log` | `PlayerHull.Hull`, 속도, Bio, 부스트, FBW, 접촉, NIL RTT, `CombatLog` | L |
| WEAPON SYSTEM | player `_build_weapon_text` | `ShipWeapons` 4종과 검, 락 상태, 미사일 락 수 | R |
| 미사일 경보 문구 | hud.gd `set_missile_warning` | `ShipTargeting.IncomingCount()` | C |
| 피격 플래시 | hud.gd `flash_damage` | `PlayerHull.Damaged` | Collimated는 전면 붉은 막, Cockpit은 MON `_Hit` · `_Glitch` |
| 지형 경고 (PULL UP) | hud.gd `set_terrain_warning` | 지형이 없어 아직 표시 안 함. 경고음 자리(`CockpitAudio.PullUpProvider`)만 있음 | 새 맵에서 |

## 2. 요청서에 있었지만 Godot HUD에는 없던 요소

아래 요소는 이번에 기존 데이터로 새로 만들었다. 요청서 이름과 실제 데이터를 대응시킨 내용이다.

| 요청서 이름 | 실제 구현 | 데이터 | 배치 |
|---|---|---|---|
| LAYA AI 오버라이드 권한 | **AI OVERRIDE AUTHORITY**. 코드에 "LAYA"라는 이름은 없다 | `TacticalAssistBridge.EffectiveAuthority` · `maxAuthority` 상한 눈금, `AiState()`, `OverrideLayers` L1 EEG · L2 LATCH · L3 SOFT · L4 FREEZE | L |
| 4채널 EEG 상태 게이지 | **EEG 4CH**: PANIC · RELAX · LOAD · READY | passive BCI UDP 5007 → `BCIStateReceiver.Panic` · `Relax` · `Load`, `OverrideLayers.EegReadiness()`, 링크와 캘리브레이션 상태 | L |
| 좌측 추력 | **THRUST**: THR · SPD · BOOST | `FlyByWire.LastOutput.force_body` / (`thrustForce` × `mainThrustRatio`), `Speed` / `EffectiveSpeedLimit`, 부스트, Bio 배율 | L |
| RWR 경보 | **RWR**: 위가 기수이고 안쪽일수록 가깝다. M = 나를 노리는 미사일, B · L = 봇 · 런처, ◇ = 나를 탐지(교전) | `Targetable.All`, `HomingMissile.target`, `EnemyBot.Engaged`, IRST | R |
| 터널비전 게이지와 효과 | **TUNNEL · G** 게이지, 모니터 `_Tunnel` (주변부 암전 · UI도 어두워짐) | `CockpitDisplay.Tunnel` = max(패닉 × 0.85, G 정규화)에 상승과 회복 스무딩을 건 값. 패닉은 EEG 수신 중이면 EEG panic, 아니면 Bio-FSM. G는 속도 변화율 | C · MON |

## 3. 파노라마 모니터 셰이더 파라미터 (`DeltaAux/PanoramicMonitor`)

| 파라미터 | 언제 | 출처 |
|---|---|---|
| `_Columns` · `_ColumnOffsetDeg` · `_BandDeg` | 항상. 가운데 띠(±`_BandDeg`)는 세로로 긴 직사각형 패널 `_Columns`장(경계 = 가는 빛 선). 띠 위 · 아래는 이음매 없는 돔 | 재질 |
| `_GaugeOn` · `_GaugeColor` · `_GaugeLineDeg` · `_LabelDeg` · `_LabelOpacity` · `_RailOpacity` · `_RailHalfDeg` · `_HatchDeg` · `_RailGapDeg` · `_TapeOpacity` · `_TapeOffsetDeg` · `_PointerDeg` · `_HideOnMainPanel` | 항상. 색은 흰색, 정면 메인 패널 안에는 헤딩 레일 없음. 기존 HUD 스타일의 헤딩 레일 1줄(360°) · 피치 테이프 2줄(-90..+90)을 모니터의 월드 방향(`UNITY_MATRIX_M`)으로 그려 기체 자세와 상관없이 실제 수평 · 수직에 고정 | 재질 |
| `_SeamDeg` · `_SeamOpacity` · `_SeamColor` | 항상 — 패널 경계에 살짝 떠 있는 가는 빛 선 (화면 효과 · 어두운 베젤 없음) | 재질 |
| `_HudBrightness` (전역) | 모니터 위 모든 UI 밝기 (야간 기본 0.5) | `PanoramicMonitor.uiBrightness` |
| `_Tunnel` | 패닉 · 고G | `CockpitDisplay.Tunnel` |
| `_Hit` | 피격하면 기수에서 뒤쪽으로 빨간 고리가 퍼지고 순간 번쩍인다. 패닉에 진입할 때도 한 번 | `PlayerHull.Damaged` → `PanoramicMonitor.Hit()` |
| `_Glitch` | 피격 순간, 그리고 패닉 지속(0.22 × panic) | `PanoramicMonitor.glitch`와 `HitGlitch` 중 큰 값 |
| `_WarnWave` | 패닉(≥ 0.6)일 때 주변부에 바깥으로 퍼지는 경고 테두리 파동 | `CockpitDisplay` |

## 4. 시선 (Gaze) 입력

`GazeTracker`의 입력원은 셋이고, 모두 같은 판정 경로로 들어간다. 그래서 시선 락온, 조준 서클 스냅, 락온 효과음(`lock`), 시선 후보음(`gaze_tick`)은 입력원과 상관없이 똑같이 동작한다.

1. 데스크톱 아이트래커 (UDP 4242)
2. OpenXR Eye Gaze: `xrGaze = EyeTracking`. OpenXR 설정에서 Eye Gaze Interaction Profile을 켜야 한다.
3. 머리 정면: `xrGaze = HeadForward`

시선 조준 버튼을 누르고 있어야 동작하는 점(조종사 우선)도 그대로다.

## 5. 위협 데이터 (`ThreatManager`) — RWR · 경보 · FBW 연결용

지금 RWR 창 · 미사일 경보는 기존대로 `Targetable` 목록을 직접 본다 (새 미사일도 `MissileBase`라 그대로 표시됨).
RWR/HUD를 센서 기준으로 바꿀 때는 플레이어의 `ThreatManager.Threats`(Urgency 높은 순)를 읽으면 된다.

| 표시 | 값 |
|---|---|
| RWR 기호 위치 | `ThreatInfo.Direction` (로컬: +X 오른쪽, +Z 앞) · `Distance` |
| RWR 기호 종류 | `Category` — RadarLock(락온) · ARH_Missile · IR_Missile · SAM_Heavy · CIWS_Fire |
| 탐지 경로 | `DetectedBy` — Rwr(레이더 송신) / Maws(모터 화염) / Truth(센서 무시 옵션) |
| SPIKE 경보 | `ThreatManager.IsSpiked` |
| 미사일 경보 · 남은 시간 | `MissileInbound`, `TryGetSoonestMissile(out t)` → `t.TimeToImpact` |
| 모터 연소 / 활공 | `IsMotorBurning` |
| Pitbull · 지령 유도 중 | `IsActiveTerminal` |
| 권장 회피 화살표 | `RecommendedManeuver` · `RecommendedEvasion`(로컬 단위 벡터) · `RecommendTerrainDescent` |
| 채프 · 플레어 잔량 | `CountermeasureDispenser.chaff` · `.flares` |
