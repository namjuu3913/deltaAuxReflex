using System;
using UnityEngine;

namespace DeltaAux.Flight
{
    /// <summary>
    /// 기동 모드 (위 → 아래 = 고보조 · 안전 → 수동 · 고위험). 최고 속력은 모두 ShipFlight.speedLimitMax(300), PANIC이면 + panicSpeedBonus(60).
    ///   Cruise   전투기식 (11g, 쓰로틀 슬라이더)
    ///   Normal   호버링 — 롤만 0° 고정(롤 축 → 요), 피치(±65°) · 요는 스틱 · 마우스, 이동은 기수 방향 3D
    ///   Extreme  자유 6DoF (배면 · 곡예 회전) + 자세 안정화 · 6DoF 감쇠
    ///   Barebone 기계식 자세 안정화만, 중력 상쇄 없음, BCI · LLM · NIL 전부 꺼짐 (PANIC 없음), 최고 속력 상시 + 60 (360)
    /// Normal · Extreme · Barebone은 지면 가까이(AGL ≤ 진입 고도)에서 자동으로 Ground Skim (FbwModeController 참고).
    /// </summary>
    public enum FlightMode { Cruise, Normal, Extreme, Barebone }

    /// <summary>
    /// AI 레이어 (Barebone에서는 전부 무효).
    ///   L3 LLM + NIL — LLM 표적 우선순위 + NIL(OpenDecider) 전술 회피 · AI 협조 보조 · 오버라이드
    ///   L2 LLM       — LLM 표적 우선순위만. PANIC이면 OpenDecider 자동 회피만 켜짐
    ///   L1 None      — AI 없음 (순수 수동). PANIC이면 OpenDecider 자동 회피만 켜짐
    /// (이름은 저장된 씬 · 바인딩 호환을 위해 그대로.)
    /// </summary>
    public enum AssistLayer { L1_Minimal, L2_Coop, L3_ActiveAI }

    public static class AssistLayerExt
    {
        /// <summary>UI 표시 이름 (L3 LLM+NIL · L2 LLM · L1 NONE).</summary>
        public static string Label(this AssistLayer l) => l switch
        {
            AssistLayer.L3_ActiveAI => "L3 LLM+NIL",
            AssistLayer.L2_Coop => "L2 LLM",
            _ => "L1 NONE",
        };

        /// <summary>LLM(표적 우선순위)을 쓰는 레이어 (L2 · L3).</summary>
        public static bool UsesLlm(this AssistLayer l) => l != AssistLayer.L1_Minimal;

        /// <summary>평시에도 NIL(전술 회피 · 협조 보조)을 쓰는 레이어 (L3).</summary>
        public static bool UsesNil(this AssistLayer l) => l == AssistLayer.L3_ActiveAI;
    }

    /// <summary>
    /// 한 모드 × 레이어 조합의 보조 모듈 가중치. 모두 실수라서 모드 · 레이어 전환 때 통째로 보간된다
    /// (켜짐/꺼짐도 0 ↔ 1 로 부드럽게 — VR 멀미 방지).
    /// 배율 항목(Scale)은 FlyByWire 인스펙터 값에 곱함 (1 = 지금 값 그대로).
    /// </summary>
    [Serializable]
    public struct FbwProfile
    {
        [Header("Core")]
        [Tooltip("중력 상쇄 0..1 (1 = 호버링, 0 = Physics.gravity 그대로 받음)")]
        [Range(0f, 1f)] public float antiGravity;
        [Tooltip("선형 감쇠 배율 (FlyByWire.linDrag × 이 값). 0 = 손을 떼도 속도 유지")]
        [Range(0f, 3f)] public float linearDamping;
        [Tooltip("측면 · 수직 드리프트 상쇄 배율 (FlyByWire.sasLinGain × 이 값)")]
        [Range(0f, 4f)] public float lateralDamping;
        [Tooltip("회전 보조 0..1 — 1 = FBW 회전 속도 제어 + 손 떼면 정지, 0 = 스틱이 곧 토크 (뉴턴 회전, 손 떼도 계속 돎)")]
        [Range(0f, 1f)] public float rotationalDamping;
        [Tooltip("자세 유지 복귀 강도 배율 (FlyByWire.attitudeKp × 이 값). 1보다 크면 자세 미세 안정화")]
        [Range(0f, 3f)] public float attitudeHold;
        [Tooltip("과회전(스핀) 방지 0..1 — 회전 보조가 꺼져 있을 때만 의미 (최소 회전 감쇠)")]
        [Range(0f, 1f)] public float antiSpin;

        [Header("Normal")]
        [Tooltip("지평선 고정 0..1 — 1이면 롤 0° (피치 ±65° · 요는 스틱), 이동은 기수(헤딩 + 피치) 기준 (Normal = 1)")]
        [Range(0f, 1f)] public float worldUp;

        [Header("Cruise")]
        [Tooltip("전투기식 입력 0..1 — 왼쪽 스틱 좌우 · 상하 평행이동 무시, 앞뒤는 쓰로틀 (Cruise = 1)")]
        [Range(0f, 1f)] public float fighterInput;
        [Tooltip("기동 한계 0..1 — 1이면 선회 가속도를 shared.cruiseMaxG로 제한 (회전 속도 상한 = 한계 g / 속력, 속도 벡터 꺾임도 같은 g까지)")]
        [Range(0f, 1f)] public float gLimit;
        [Tooltip("공력 정렬 (1/s) — 속도 벡터를 기수 방향으로 돌리는 빠르기. 0 = 끔")]
        [Range(0f, 6f)] public float aeroAlignment;
        [Tooltip("자동 수평 유지 (롤 입력이 없을 때 날개 수평)")]
        [Range(0f, 1f)] public float autoLevel;
        [Tooltip("고도 유지 (수직 입력이 없을 때 고도 기억)")]
        [Range(0f, 1f)] public float altitudeHold;
        [Tooltip("순항 속도 유지 (전진 입력이 없을 때 속도 기억)")]
        [Range(0f, 1f)] public float cruiseSpeedHold;
        [Tooltip("지형 추적 (TFR) — 고도 유지를 지면 위 고도 기준으로 + 앞쪽 지형 미리 봄")]
        [Range(0f, 1f)] public float terrainFollow;

        [Header("Safety")]
        [Tooltip("Auto-GCAS 충돌 방지 0..1")]
        [Range(0f, 1f)] public float gcas;
        [Tooltip("GCAS가 기수까지 돌려 회피 (순항처럼 속도가 기수를 따라갈 때 필요)")]
        [Range(0f, 1f)] public float gcasRotate;
        [Tooltip("최고속 제한 (조종사가 정한 최고속 넘으면 감속)")]
        [Range(0f, 1f)] public float speedGovernor;

        [Header("Pilot")]
        [Tooltip("조종사 입력 증폭 (작은 입력도 크게, 1 = 그대로)")]
        [Range(1f, 2f)] public float inputGain;
        [Tooltip("최대 회전 속도 배율 (FBW 권한)")]
        [Range(0.5f, 1.5f)] public float rateAuthority;

        [Header("AI")]
        [Tooltip("AI 협조 보조 (NIL 기동 · 정렬 등, 조종사 우선 블렌딩) 허용 정도")]
        [Range(0f, 1f)] public float aiAssist;
        [Tooltip("AI 오버라이드 (위협 회피 · 추력/자세 오버라이드 · AI 부스트) 허용 정도")]
        [Range(0f, 1f)] public float aiOverride;
        [Tooltip("1이면 AI 오버라이드는 치명적 위협(직격 · 충돌 직전) 플래그가 있을 때만")]
        [Range(0f, 1f)] public float aiCriticalOnly;
        [Tooltip("AI 위협 회피 (NIL 판단 · 급회피 부스트 · 다단 기동) 허용 — 평시엔 L3만. L1 · L2는 PANIC일 때만 컨트롤러가 켬. aiCriticalOnly 적용")]
        [Range(0f, 1f)] public float aiEvasion;

        public static FbwProfile Lerp(in FbwProfile a, in FbwProfile b, float t)
        {
            float L(float x, float y) => x + (y - x) * t;
            return new FbwProfile
            {
                antiGravity = L(a.antiGravity, b.antiGravity),
                linearDamping = L(a.linearDamping, b.linearDamping),
                lateralDamping = L(a.lateralDamping, b.lateralDamping),
                rotationalDamping = L(a.rotationalDamping, b.rotationalDamping),
                attitudeHold = L(a.attitudeHold, b.attitudeHold),
                antiSpin = L(a.antiSpin, b.antiSpin),
                fighterInput = L(a.fighterInput, b.fighterInput),
                worldUp = L(a.worldUp, b.worldUp),
                gLimit = L(a.gLimit, b.gLimit),
                aeroAlignment = L(a.aeroAlignment, b.aeroAlignment),
                autoLevel = L(a.autoLevel, b.autoLevel),
                altitudeHold = L(a.altitudeHold, b.altitudeHold),
                cruiseSpeedHold = L(a.cruiseSpeedHold, b.cruiseSpeedHold),
                terrainFollow = L(a.terrainFollow, b.terrainFollow),
                gcas = L(a.gcas, b.gcas),
                gcasRotate = L(a.gcasRotate, b.gcasRotate),
                speedGovernor = L(a.speedGovernor, b.speedGovernor),
                inputGain = L(a.inputGain, b.inputGain),
                rateAuthority = L(a.rateAuthority, b.rateAuthority),
                aiAssist = L(a.aiAssist, b.aiAssist),
                aiOverride = L(a.aiOverride, b.aiOverride),
                aiCriticalOnly = L(a.aiCriticalOnly, b.aiCriticalOnly),
                aiEvasion = L(a.aiEvasion, b.aiEvasion),
            };
        }

        /// <summary>모든 보조 꺼짐 (중력 그대로, 감쇠 · 정렬 · GCAS · AI 없음, 스틱 = 토크).</summary>
        public static FbwProfile Off => new FbwProfile { inputGain = 1f, rateAuthority = 1f };

        /// <summary>기존 비행과 같은 값 (모드 시스템 없이 FlyByWire만 쓸 때).</summary>
        public static FbwProfile Legacy => new FbwProfile
        {
            antiGravity = 1f, linearDamping = 1f, lateralDamping = 1f, rotationalDamping = 1f, attitudeHold = 1f,
            speedGovernor = 1f, inputGain = 1f, rateAuthority = 1f, aiAssist = 1f, aiOverride = 1f, aiEvasion = 1f,
        };
    }

    /// <summary>한 기동 모드의 레이어 3단계.</summary>
    [Serializable]
    public sealed class FbwModeLayers
    {
        public FbwProfile L1;
        public FbwProfile L2;
        public FbwProfile L3;

        public FbwProfile Get(AssistLayer l) => l switch
        {
            AssistLayer.L1_Minimal => L1,
            AssistLayer.L2_Coop => L2,
            _ => L3,
        };
    }

    /// <summary>모드 × 레이어 표 (Barebone은 레이어와 무관하게 같은 프로필 — 세 칸 모두 같은 값).</summary>
    [Serializable]
    public sealed class FbwModeTable
    {
        public FbwModeLayers cruise = DefaultCruise();
        public FbwModeLayers normal = DefaultNormal();
        public FbwModeLayers extreme = DefaultExtreme();
        public FbwModeLayers barebone = DefaultBarebone();

        public FbwProfile Get(FlightMode m, AssistLayer l) => m switch
        {
            FlightMode.Cruise => cruise.Get(l),
            FlightMode.Normal => normal.Get(l),
            FlightMode.Extreme => extreme.Get(l),
            _ => barebone.L1,   // Barebone은 레이어 없음 (AI 꺼짐)
        };

        /// <summary>Cruise 표 버전. 기본값이 바뀌면 올리고 MigrateCruise가 저장된 옛 값을 새 기본값으로 바꿈.</summary>
        public const int CruiseSpecVersion = 8;

        /// <summary>
        /// 저장된 옛 Cruise 값(v1: 수평 · 고도 유지가 바로 끼어듦, AI 협조 보조, 기동 한계 없음)을 F-16식 기본값으로.
        /// 바꿨으면 true.
        /// </summary>
        public static bool MigrateCruise(ref int version, FbwModeTable table, FbwSharedSettings shared)
        {
            if (version >= CruiseSpecVersion) return false;
            if (version < 2)
            {
                if (table != null) table.cruise = DefaultCruise();
                if (shared != null)
                {
                    shared.holdCaptureDelay = 1f;
                    shared.cruiseMaxG = 11f;
                }
            }
            if (version < 3 && table != null)
            {
                // v3: L2(협조)에서도 AI 위협 회피 허용 — 다른 값은 그대로 두고 회피 관련 값만
                table.cruise.L2.aiOverride = 1f;
                table.normal.L2.aiOverride = 1f;
                table.extreme.L2.aiOverride = 1f;
                table.extreme.L2.aiCriticalOnly = 1f;
            }
            if (version < 4 && table != null)
            {
                // v4: 레이어별 SAM 회피 — 모든 레이어에서 AI 위협 회피 허용 (L1 = 다단 기동만), Extreme은 치명적 위협 때만
                foreach (var ml in new[] { table.cruise, table.normal, table.extreme })
                {
                    ml.L1.aiEvasion = ml.L2.aiEvasion = ml.L3.aiEvasion = 1f;
                }
                table.extreme.L1.aiCriticalOnly = 1f;
            }
            if (version < 5 && shared != null)
                shared.evasionBoostSpeed = 60f;   // v5: AI 회피 부스트 40 → 60 m/s (SAM 실측: 40이면 다단 기동 최대 빗나감 ~22 m < 근접신관 30 m)
            if (version < 6 && table != null)
            {
                // v6: Normal = 지평선 고정 고속 호버링, Barebone도 레이어 사용
                table.normal.L1.worldUp = table.normal.L2.worldUp = table.normal.L3.worldUp = 1f;
                table.barebone = DefaultBarebone();
            }
            if (version < 7 && table != null)
                table.extreme = DefaultExtreme();   // v7: Extreme = 자세 안정화 + 6DoF 감쇠 (완전 뉴턴은 Barebone L1)
            if (version < 8 && table != null)
            {
                // v8: AI 레이어 재정의 (L3 LLM+NIL / L2 LLM / L1 없음 — L1 · L2 회피는 PANIC 때만 컨트롤러가 켬),
                //     Normal = 시선 이동 (기체 수평 고정), Barebone = 레이어 없는 기계식 안정화 한 가지
                foreach (var ml in new[] { table.cruise, table.normal, table.extreme })
                    ApplyAiLayers(ml);
                table.barebone = DefaultBarebone();
            }
            version = CruiseSpecVersion;
            return true;
        }

        // ── 기본값 ──
        // AI 가중치(aiAssist · aiOverride · aiEvasion · aiCriticalOnly)는 레이어가 정함 (ApplyAiLayers):
        //   L1 · L2 = 0 (평시 AI 없음 — PANIC이면 컨트롤러가 회피만 켬), L3 = 회피 · 오버라이드 (+ Normal · Extreme은 협조 보조)
        // 나머지(감쇠 · 자세 · GCAS · 순항 보조)는 FBW 기계 보조라서 레이어와 무관하게 모드가 정함.

        /// <summary>레이어 의미대로 AI 가중치만 다시 씀 (L1 · L2 = 0, L3 = 회피 + 오버라이드 + 협조 보조 — Cruise는 협조 보조 제외).</summary>
        static void ApplyAiLayers(FbwModeLayers ml)
        {
            ml.L1.aiAssist = ml.L1.aiOverride = ml.L1.aiEvasion = ml.L1.aiCriticalOnly = 0f;
            ml.L2.aiAssist = ml.L2.aiOverride = ml.L2.aiEvasion = ml.L2.aiCriticalOnly = 0f;
            ml.L3.aiOverride = ml.L3.aiEvasion = 1f;
            ml.L3.aiCriticalOnly = 0f;
            ml.L3.aiAssist = ml.L3.fighterInput < 0.5f ? 1f : 0f;   // Cruise는 협조 보조 끔 (비행기 조종에 섞이면 원하는 대로 못 감)
        }

        // Cruise  F-16식: 스틱 = 회전 명령(11g 한계), 손 떼면 그 자세 · 비행경로 유지 — 조종사가 기동하는 동안엔 보조가 끼어들지 않음
        //   L1 공력 정렬 + 중력 상쇄 + 강한 감쇠 / L2 + 수평 · 고도 · 속도 유지 (거의 수평으로 손을 뗐을 때만) / L3 + TFR
        static FbwModeLayers DefaultCruise()
        {
            var l1 = new FbwProfile
            {
                antiGravity = 1f, linearDamping = 1f, lateralDamping = 2.5f, rotationalDamping = 1f, attitudeHold = 1f,
                fighterInput = 1f, gLimit = 1f, aeroAlignment = 2.5f, gcas = 1f, gcasRotate = 1f, speedGovernor = 1f,
                inputGain = 1f, rateAuthority = 1f,
            };
            var l2 = l1;
            l2.autoLevel = 1f; l2.altitudeHold = 1f; l2.cruiseSpeedHold = 1f;
            var l3 = l2;
            l3.terrainFollow = 1f;
            var ml = new FbwModeLayers { L1 = l1, L2 = l2, L3 = l3 };
            ApplyAiLayers(ml);
            return ml;
        }

        // Normal  호버링: 롤 0° 고정, 피치 · 요는 스틱 · 마우스, 이동 = 기수 방향
        //   L1 중력 상쇄 + 감쇠 + GCAS / L2 + 입력 증폭 · 자세 미세 안정화 / L3 L2 + AI
        static FbwModeLayers DefaultNormal()
        {
            var l1 = new FbwProfile
            {
                antiGravity = 1f, linearDamping = 1f, lateralDamping = 1f, rotationalDamping = 1f, attitudeHold = 1f,
                gcas = 1f, speedGovernor = 1f, inputGain = 1f, rateAuthority = 1f, worldUp = 1f,
            };
            var l2 = l1;
            l2.inputGain = 1.2f; l2.rateAuthority = 1.1f; l2.attitudeHold = 1.5f;
            var l3 = l2;
            var ml = new FbwModeLayers { L1 = l1, L2 = l2, L3 = l3 };
            ApplyAiLayers(ml);
            return ml;
        }

        // Extreme 자유 6DoF (배면 · 곡예 회전 — 자세 제한 없음) + 자세 안정화 · 6DoF 감쇠
        //   스틱을 놓으면 회전이 바로 멈추고 그 자세(배면 · 기울기 포함)를 유지, 이동 관성도 잡아 줌
        //   L1 자세 안정화 + 감쇠 + 중력 상쇄 + GCAS / L2 + 입력 증폭 · 자세 안정화 강화 / L3 L2 + AI
        public static FbwModeLayers DefaultExtreme()
        {
            var l1 = new FbwProfile
            {
                antiGravity = 1f, linearDamping = 1f, lateralDamping = 1f, rotationalDamping = 1f, attitudeHold = 1f,
                gcas = 1f, speedGovernor = 1f, inputGain = 1f, rateAuthority = 1f,
            };
            var l2 = l1;
            l2.inputGain = 1.2f; l2.rateAuthority = 1.1f; l2.attitudeHold = 1.5f;
            var l3 = l2;
            var ml = new FbwModeLayers { L1 = l1, L2 = l2, L3 = l3 };
            ApplyAiLayers(ml);
            return ml;
        }

        // Barebone 순수 기계식 자세 안정화 (회전 정지 · 자세 유지 + 기본 감쇠)만. 중력 상쇄 · GCAS · AI 없음, 레이어 무관 (세 칸 같은 값)
        public static FbwModeLayers DefaultBarebone()
        {
            var p = new FbwProfile
            {
                linearDamping = 1f, lateralDamping = 1f, rotationalDamping = 1f, attitudeHold = 1f,
                speedGovernor = 1f, inputGain = 1f, rateAuthority = 1f,
            };
            return new FbwModeLayers { L1 = p, L2 = p, L3 = p };
        }
    }

    /// <summary>모드와 상관없는 모듈 공통 튜닝.</summary>
    [Serializable]
    public sealed class FbwSharedSettings
    {
        [Header("Blending (VR 멀미 방지)")]
        [Tooltip("모드 · 레이어가 바뀔 때 모든 가중치를 이 시간(s) 동안 부드럽게 (smoothstep)")]
        [Range(0.1f, 1.5f)] public float blendTime = 0.4f;

        [Header("Auto-GCAS")]
        [Tooltip("감지 거리 = 속도 × 이 시간 (s)")]
        [Range(0.3f, 4f)] public float gcasLookahead = 1.5f;
        [Tooltip("최소 감지 거리 (m)")]
        public float gcasMinDistance = 15f;
        [Tooltip("감지 구 반지름 (m, 기체 크기)")]
        public float gcasProbeRadius = 2.6f;
        [Tooltip("장애물과 유지할 거리 (m)")]
        public float gcasStandoff = 15f;
        [Tooltip("이 속도(m/s) 아래면 속도 대신 조종사가 미는 방향으로 감지")]
        public float gcasMinSpeed = 3f;
        [Tooltip("최대 강제 회피 가속도 (m/s²)")]
        public float gcasMaxAccel = 60f;
        [Tooltip("장애물 쪽 속도를 없애는 강도 (1/s)")]
        public float gcasBrakeGain = 4f;
        [Tooltip("충돌까지 이 시간(s) 아래면 치명적 위협 (Extreme L3 AI 개입 근거)")]
        public float gcasCriticalTtc = 1f;

        [Header("Cruise maneuver limit")]
        [Tooltip("Cruise 기동 한계 (g) — 선회 가속도 상한")]
        public float cruiseMaxG = 11f;

        [Header("Cruise assist")]
        [Tooltip("공력 정렬이 작동하는 최소 속도 (m/s)")]
        public float aeroMinSpeed = 8f;
        [Tooltip("수평 유지: 기울기(rad) → 롤 명령")]
        public float autoLevelGain = 1.5f;
        [Tooltip("수평 유지는 기울기가 이 각도(°) 안일 때만 — 일부러 기울인 선회는 그대로 둠")]
        public float autoLevelMaxBankDeg = 10f;
        [Tooltip("고도 유지는 기울기가 이 각도(°) 안이고")]
        public float altHoldMaxBankDeg = 10f;
        [Tooltip("비행경로각이 이 각도(°) 안일 때만 잡음 — 상승 · 강하 중에 손을 떼면 그 경로를 유지")]
        public float altHoldMaxPathDeg = 5f;
        [Tooltip("고도 오차(m) → 목표 상승률 (1/s)")]
        public float altitudeGain = 0.6f;
        [Tooltip("최대 상승 · 하강률 (m/s)")]
        public float maxClimbRate = 25f;
        [Tooltip("상승률 오차 → 수직 가속 (1/s)")]
        public float climbRateGain = 2f;
        [Tooltip("비행경로각 오차(rad) → 피치 명령")]
        public float pitchGain = 2.5f;
        [Tooltip("최대 비행경로각 (°)")]
        public float maxFlightPathDeg = 30f;
        [Tooltip("속도 오차 → 가속 (1/s)")]
        public float speedHoldGain = 1.2f;
        [Tooltip("쓰로틀 속도 제어의 최대 가감속 (m/s², 항력 보충 제외) — 쓰로틀을 확 밀어도 급가속하지 않게")]
        public float cruiseMaxAccel = 40f;
        [Tooltip("입력을 뗀 뒤 이 시간(s) 지나야 수평 · 고도 · 속도 유지가 시작")]
        public float holdCaptureDelay = 1f;
        [Tooltip("이 값 아래 입력은 '손 뗌'")]
        [Range(0f, 0.3f)] public float pilotDeadzone = 0.05f;

        [Header("Terrain following (TFR)")]
        [Tooltip("지면 위 최소 고도 (m)")]
        public float tfrMinClearance = 40f;
        [Tooltip("이보다 높이서 손을 떼면 TFR 대신 기압 고도 유지 (m)")]
        public float tfrMaxClearance = 400f;
        [Tooltip("앞쪽 지형을 볼 시간들 (s)")]
        public float[] tfrLookaheadTimes = { 0.5f, 1f, 2f, 3f };

        [Header("Anti-spin (Extreme L2)")]
        [Tooltip("이 각속도(rad/s) 넘는 부분을 강하게 잡음")]
        public float antiSpinRate = 3f;
        [Tooltip("넘은 부분 감쇠 (1/s)")]
        public float antiSpinGain = 6f;
        [Tooltip("전체 각속도 최소 감쇠 (1/s)")]
        public float antiSpinBase = 0.3f;

        [Header("Threat (Extreme L3)")]
        [Tooltip("나를 노리는 미사일이 이 시간(s) 안에 오면 치명적 위협")]
        public float missileCriticalTtc = 1.5f;

        [Header("AI evasion")]
        [Tooltip("AI 회피 부스트 속도 (m/s) — 다단 기동 · 급회피 · 채프 이탈. 조종사 부스트(ShipFlight.boostSpeed)와 별개")]
        public float evasionBoostSpeed = 60f;
    }
}
