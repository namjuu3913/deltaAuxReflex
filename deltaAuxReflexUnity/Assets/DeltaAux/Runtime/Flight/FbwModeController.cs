using System;
using DeltaAux.Combat;
using DeltaAux.Input;
using UnityEngine;

namespace DeltaAux.Flight
{
    /// <summary>
    /// 모듈형 플라이바이와이어 — 기동 모드(FlightMode) × 보조 레이어(AssistLayer) 매트릭스.
    ///
    /// 한 물리 틱 (ShipFlight.HandleFlight가 부름):
    ///   Tick ─ 모드 · 레이어 변경 감지, 임시 레이어 승격 타이머, 치명적 위협 판정, 가중치 보간
    ///   ShapePilot ─ 조종사 입력 증폭
    ///   (TacticalAssistBridge.Blend ─ AI 협조 보조 / 위협 회피, 이 컨트롤러의 aiAssist · aiOverride 가중치로 제한)
    ///   ShapeCommands ─ CruiseAssist → AI 오버라이드 주입 → Auto-GCAS 명령 정리 · 기수 회피
    ///   ConfigureFbw ─ FlyByWire 감쇠 · 자세 유지 · 회전 보조(뉴턴 회전) 배율
    ///   (FlyByWire.Step)
    ///   ApplyForces ─ 중력(상쇄) → 공력 정렬 → GCAS 강제 회피 추력 → AI 회피 추력
    ///
    /// 모드 · 레이어가 바뀌면 모든 가중치를 shared.blendTime(기본 0.4 s) 동안 smoothstep으로 보간 (VR 멀미 방지).
    ///
    /// AI 레이어 (AssistLayer): L3 LLM + NIL / L2 LLM / L1 없음. L1 · L2에서 PANIC(BciLayerLink가 SetPanicEvasion)이면
    ///   OpenDecider(NIL) 자동 회피만 켬 — 협조 보조 · 오버라이드는 그대로 꺼짐.
    /// Barebone: 레이어와 무관한 기계식 안정화 한 가지, 중력 상쇄 없음, BCI · LLM · NIL · 자동 회피 전부 꺼짐
    ///   (진입하면 PANIC 회피 · 임시 레이어 승격 해제. 조종사가 고른 레이어는 기억했다가 Barebone을 나가면 다시 적용).
    /// Ground Skim (Normal · Extreme · Barebone): 지면 위 고도(AGL)가 skimEnterAltitude 이하면 자동 진입, skimExitAltitude 이상이면 해제
    ///   (히스테리시스). 진입 중엔 기체 피치 · 롤 0° 고정(요만 스틱), 이동은 수평 헤딩 기준, 고도는 상승 · 하강 입력(heave)으로만 —
    ///   시선 · 피치로는 못 바꿈. 중력은 지면 효과로 상쇄 (Barebone 포함), 수직 속도는 지면 효과 감쇠.
    /// 이 컴포넌트가 없으면 ShipFlight는 예전과 똑같이 동작 (중력 없음 · FlyByWire 값 그대로).
    /// </summary>
    [RequireComponent(typeof(ShipFlight))]
    [DefaultExecutionOrder(-55)]
    public sealed class FbwModeController : MonoBehaviour, IFbwAiHook
    {
        [Header("State (플레이 중 바꾸면 보간되어 반영)")]
        [SerializeField] FlightMode flightMode = FlightMode.Normal;
        [SerializeField] AssistLayer assistLayer = AssistLayer.L3_ActiveAI;

        [Header("Normal (롤만 0° 고정 — 피치 · 요는 스틱 · 마우스)")]
        [Tooltip("Normal · Ground Skim에서 오른손 스틱 좌우(롤 축) 입력을 좌우 선회(요)로 — 끄면 트위스트만 요")]
        public bool useRollAxisAsYawInNormal = true;
        [Tooltip("Normal 기체 피치 한계 (±°) — 마우스 · 스틱 피치로 기수를 올리고 내림, 이동은 기수 방향 (Ground Skim이면 0° 고정)")]
        [Range(10f, 85f)] public float normalPitchLimit = 65f;
        [Tooltip("수평 고정 자세 추종 고유진동수 (rad/s, 임계 감쇠) — 클수록 단단하게")]
        [Range(2f, 20f)] public float normalAttitudeOmega = 8f;

        [Header("Ground Skim (Normal · Extreme · Barebone 자동)")]
        [Tooltip("지면 가까이에서 자동 Ground Skim")]
        [SerializeField] bool groundSkimEnabled = true;
        [Tooltip("지면 위 고도(AGL)가 이 값(m) 이하로 내려가면 진입")]
        [SerializeField, Min(0f)] float skimEnterAltitude = 25f;
        [Tooltip("이 값(m) 이상으로 올라가야 해제 — 진입 고도보다 높게 (히스테리시스, 경계에서 깜빡임 방지)")]
        [SerializeField, Min(0f)] float skimExitAltitude = 40f;
        [Tooltip("지면 효과 수직 감쇠 (1/s) — 상승 · 하강 입력이 없으면 수직 속도를 잡음 (Barebone처럼 감쇠가 약한 모드도 고도 유지)")]
        [SerializeField, Range(0f, 6f)] float groundEffectDamping = 1.5f;
        [Tooltip("Ground Skim 중 Auto-GCAS가 바로 아래 지면을 무시하는 최소 높이 (m) — 하강 키로 이 높이까지는 내려감. " +
                 "실제 기준 = 이 값 + 하강 속도 × skimGcasLead (빠르게 내려가면 더 일찍 개입)")]
        [SerializeField, Min(0f)] float skimGcasFloor = 4f;
        [Tooltip("Ground Skim GCAS 바닥 높이에 더하는 하강 속도 여유 (s)")]
        [SerializeField, Range(0f, 2f)] float skimGcasLead = 0.6f;
        [Tooltip("Ground Skim GCAS 무시는 감지 지점이 바로 아래 지면 + 이 높이(m) 이하일 때만 — 앞쪽 오르막은 GCAS가 막음")]
        [SerializeField, Min(0f)] float skimSlopeMargin = 1.5f;

        [Header("Cruise throttle (조이스틱 베이스 쓰로틀 슬라이더)")]
        [Tooltip("슬라이더 방향 반전 (T.16000M: 앞으로 밀면 raw가 작아짐 → 켬)")]
        public bool invertThrottleSlider = true;
        [Tooltip("슬라이더가 없을 때 (키보드 · 에디터 테스트) 쓰는 쓰로틀 0..1")]
        [Range(0f, 1f)] public float debugCruiseThrottle = 0.3f;
        [Tooltip("지금 적용 중인 쓰로틀 (읽기 전용). 0..1 × ShipFlight.speedLimitMax = 목표 순항 속도")]
        [Range(0f, 1f)] [SerializeField] float cruiseThrottle;

        [Header("Tuning (에셋을 지정하면 에셋 값 우선)")]
        public FbwTuning tuningAsset;
        public FbwModeTable table = new FbwModeTable();
        public FbwSharedSettings shared = new FbwSharedSettings();

        [SerializeField, HideInInspector] int cruiseSpecVersion;   // 0 = 옛 씬 값 (Awake · OnValidate에서 한 번 새 Cruise 기본값으로)

        [Header("Live (읽기 전용 — 지금 적용 중인 보간된 가중치)")]
        [SerializeField] FbwProfile live = FbwProfile.Legacy;
        [SerializeField] string liveStatus = "";

        /// <summary>기동 모드가 바뀜 (새 모드).</summary>
        public event Action<FlightMode> OnFlightModeChanged;
        /// <summary>실제 적용 레이어가 바뀜 (임시 승격 · 해제 포함).</summary>
        public event Action<AssistLayer> OnAssistLayerChanged;
        /// <summary>Auto-GCAS 작동 시작 (장애물까지 거리 m).</summary>
        public event Action<float> OnGCASActivated;
        public event Action OnGCASDeactivated;
        /// <summary>치명적 위협 플래그가 새로 켜짐 (근거).</summary>
        public event Action<string> OnCriticalThreat;
        /// <summary>Ground Skim 진입(true) / 해제(false).</summary>
        public event Action<bool> OnGroundSkimChanged;
        /// <summary>PANIC 자동 회피(L1 · L2) 켜짐(true) / 꺼짐(false).</summary>
        public event Action<bool> OnPanicEvasionChanged;

        // ── 상태 ──
        public FlightMode Mode => appliedMode;
        /// <summary>조종사가 고른 레이어 (임시 승격과 무관).</summary>
        public AssistLayer BaseLayer => assistLayer;
        /// <summary>지금 적용 중인 레이어 (임시 승격 중이면 승격된 값).</summary>
        public AssistLayer EffectiveLayer => layerOverrideLeft > 0f ? layerOverride : assistLayer;
        public bool IsLayerOverridden => layerOverrideLeft > 0f;
        public float LayerOverrideTimeLeft => layerOverrideLeft;
        /// <summary>지금 적용 중인 (보간된) 가중치.</summary>
        public FbwProfile Current => live;
        public bool IsBlending => blendT < Blend;
        /// <summary>보간 진행 0..1 (1 = 끝).</summary>
        public float BlendProgress => Mathf.Clamp01(blendT / Blend);
        public bool CriticalThreat => criticalLeft > 0f;
        public string CriticalReason { get; private set; } = "";
        public AutoGcas Gcas { get; } = new AutoGcas();
        public CruiseAssist Cruise { get; } = new CruiseAssist();
        /// <summary>GCAS가 지금 실제로 개입 중인가 (위험 × 가중치).</summary>
        public bool GcasActive => Gcas.Danger * live.gcas > 0f;
        /// <summary>FBW가 켜져 있고 이 컨트롤러가 충돌 방지를 맡음 (TacticalAssistBridge는 자기 회피 대신 이 값을 씀).</summary>
        public bool HandlesCollision => isActiveAndEnabled && fbw != null && fbw.IsActive;
        /// <summary>AI 협조 보조 가중치 0..1.</summary>
        public float AiAssistWeight => live.aiAssist;
        public bool AllowsAiOverride => AiOverrideWeight(false) >= 0.5f;
        /// <summary>AI 위협 회피(급회피 부스트 · 다단 기동)가 지금 허용되는가 (L3, 또는 L1 · L2 PANIC).</summary>
        public bool AllowsAiEvasion => AiEvasionWeight(false) >= 0.5f;
        /// <summary>AI 위협 회피를 아예 안 하는 상태가 아님 (치명적 위협 전용 가중치도 허용으로 봄) — ThreatAdvisor가 NIL에 물을지.</summary>
        public bool EvasionPermitted => live.aiEvasion >= 0.01f || PanicEvasionActive;

        /// <summary>BCI · LLM · NIL이 살아 있는 모드 (Barebone = false).</summary>
        public bool AiSystemsEnabled => appliedMode != FlightMode.Barebone;
        /// <summary>BCI(뇌파 · Bio-FSM PANIC)를 반영 (Barebone = false — PANIC 자체가 없음).</summary>
        public bool BciEnabled => AiSystemsEnabled;
        /// <summary>AI 레이어가 실제로 적용 중인 레이어 (Barebone이면 null).</summary>
        public AssistLayer? ActiveAiLayer => AiSystemsEnabled ? EffectiveLayer : (AssistLayer?)null;
        /// <summary>LLM(표적 우선순위) 허용 — L2 · L3.</summary>
        public bool AllowsLlm => AiSystemsEnabled && EffectiveLayer.UsesLlm();
        /// <summary>NIL(OpenDecider) 허용 — L3, 또는 L1 · L2 PANIC 자동 회피 중 (회피 질의만).</summary>
        public bool AllowsNil => AiSystemsEnabled && (EffectiveLayer.UsesNil() || PanicEvasionActive);
        /// <summary>PANIC으로 OpenDecider 자동 회피가 켜져 있음 (BciLayerLink가 계속 갱신, Barebone이면 false).</summary>
        public bool PanicEvasionActive => panicEvadeLeft > 0f && AiSystemsEnabled;
        public float PanicEvasionTimeLeft => PanicEvasionActive ? panicEvadeLeft : 0f;

        /// <summary>Ground Skim 중 (자동, 히스테리시스).</summary>
        public bool GroundSkimActive => skimActive;
        /// <summary>Ground Skim 보간 가중치 0..1.</summary>
        public float GroundSkimWeight => skimW;
        /// <summary>마지막으로 잰 지면 위 고도 (m, 지면 없으면 ∞).</summary>
        public float GroundAltitude { get; private set; } = float.PositiveInfinity;
        /// <summary>지금 모드가 Ground Skim을 쓰는 모드 (Normal · Extreme · Barebone).</summary>
        public bool SkimAllowedInMode => appliedMode != FlightMode.Cruise;
        public float SkimEnterAltitude { get => skimEnterAltitude; set { skimEnterAltitude = Mathf.Max(value, 0f); ClampSkim(); } }
        public float SkimExitAltitude { get => skimExitAltitude; set { skimExitAltitude = Mathf.Max(value, 0f); ClampSkim(); } }
        public bool GroundSkimEnabled { get => groundSkimEnabled; set => groundSkimEnabled = value; }
        /// <summary>최고속 제한 가중치 (Barebone = 0).</summary>
        public float SpeedGovernor => live.speedGovernor;
        /// <summary>이번 틱 AI가 명령에 섞인 정도 (주입 + 전술 AI 중 큰 쪽).</summary>
        public float AiIntervention { get; private set; }
        public string Source { get; private set; } = "";
        /// <summary>지금 적용 중인 순항 쓰로틀 0..1 (진입 합류 중이면 합류 값).</summary>
        public float CruiseThrottle => cruiseThrottle;
        /// <summary>슬라이더(또는 debugCruiseThrottle)가 가리키는 쓰로틀 0..1.</summary>
        public float ThrottleInput { get; private set; }
        /// <summary>쓰로틀 입력이 물리 슬라이더에서 오는가 (false = debugCruiseThrottle).</summary>
        public bool ThrottleFromSlider { get; private set; }
        /// <summary>쓰로틀이 정하는 목표 순항 속도 (m/s) — 쓰로틀 1 = 지금 최고 속력 (PANIC이면 + 보너스).</summary>
        public float CruiseTargetSpeed => cruiseThrottle * SpeedMax;
        /// <summary>쓰로틀이 전진 출력을 맡는 중 (Cruise, 보간 가중치 > 0).</summary>
        public bool ThrottleActive => live.fighterInput > 0.001f;
        /// <summary>ShipFlight 최고속 제한의 하한 — 쓰로틀 목표 속도를 최고속 제한이 막지 않게.</summary>
        public float CruiseSpeedCeiling => ThrottleActive ? CruiseTargetSpeed * 1.05f : 0f;

        ShipFlight ship;
        FlyByWire fbw;
        Rigidbody body;
        FlightMode appliedMode;
        AssistLayer appliedLayer;
        FbwProfile blendFrom;
        float blendT = float.PositiveInfinity;
        AssistLayer layerOverride;
        float layerOverrideLeft;
        float criticalLeft;
        float panicEvadeLeft;
        bool panicEvadeWas;
        bool skimActive;
        float skimW;
        float lastHeave;
        bool gcasWasActive;
        float bridgeAuthority;
        float throttleMergeFrom, throttleMergeT = float.PositiveInfinity;

        // AI 주입
        Vector3 aiT, aiR;
        float aiAuth, aiLeft;
        bool aiCritical;
        Vector3 aiAvoidDir;
        float aiAvoidAccel, aiAvoidLeft;
        bool aiAvoidCritical;

        /// <summary>기동 한계 가속도 (m/s²): gLimit 1 = cruiseMaxG, 보간 중엔 100 g(사실상 없음)에서 부드럽게.</summary>
        float ManeuverAccel => Mathf.Lerp(100f, S.cruiseMaxG, Mathf.Clamp01(live.gLimit)) * 9.81f;

        /// <summary>지난 물리 틱의 선회 가속도 (g, 속도 방향과 수직 성분) — 튜닝 · 테스트용.</summary>
        public float TurnG { get; private set; }
        Vector3 prevVel;

        FbwModeTable Table => tuningAsset != null ? tuningAsset.table : table;
        FbwSharedSettings S => tuningAsset != null ? tuningAsset.shared : shared;
        /// <summary>지금 쓰는 공통 설정 (튜닝 에셋이 있으면 그것).</summary>
        public FbwSharedSettings Shared => S;
        /// <summary>AI 회피 부스트 속도 (m/s).</summary>
        public float EvasionBoostSpeed => S.evasionBoostSpeed;
        float Blend => Mathf.Max(currentBlend > 0f ? currentBlend : S.blendTime, 0.01f);

        void OnValidate()
        {
            if (FbwModeTable.MigrateCruise(ref cruiseSpecVersion, table, shared))
                Debug.Log("[FBW] 모드 × 레이어 표를 새 기본값으로 바꿈 (v8: L3 LLM+NIL / L2 LLM / L1 없음, Normal 시선 이동, Barebone 단일) — 씬을 저장하세요.");
            ClampSkim();
        }

        /// <summary>해제 고도는 진입 고도보다 최소 1 m 위 (히스테리시스가 0이면 경계에서 깜빡임).</summary>
        void ClampSkim()
        {
            if (skimExitAltitude < skimEnterAltitude + 1f) skimExitAltitude = skimEnterAltitude + 1f;
        }

        void Awake()
        {
            FbwModeTable.MigrateCruise(ref cruiseSpecVersion, table, shared);
            ship = GetComponent<ShipFlight>();
            fbw = GetComponent<FlyByWire>();
            body = GetComponent<Rigidbody>();
            appliedMode = flightMode;
            appliedLayer = EffectiveLayer;
            live = Target();   // 시작은 보간 없이
            ClampSkim();
        }

        void OnDisable()
        {
            if (fbw != null) fbw.Scales = FbwAssistScales.Identity;   // 꺼지면 FlyByWire 값 그대로
        }

        // ─────────────────────────────────────────────
        //  외부 API
        // ─────────────────────────────────────────────
        public void SetFlightMode(FlightMode mode)
        {
            flightMode = mode;
            ApplyStateChanges();
        }

        public void SetAssistLayer(AssistLayer layer)
        {
            assistLayer = layer;
            ApplyStateChanges();
        }

        /// <summary>
        /// 위기 상황: duration 동안 레이어를 layer로 (보통 L3 승격). 끝나면 원래 레이어로 보간 복귀.
        /// releaseBlend > 0이면 복귀할 때만 그 시간(s)으로 보간 (제어권을 천천히 돌려줌). 같은 값으로 계속 부르면 유지.
        /// </summary>
        public void SetTemporaryLayerOverride(AssistLayer layer, float duration, float releaseBlend = -1f)
        {
            if (duration <= 0f) { ClearTemporaryLayerOverride(); return; }
            layerOverride = layer;
            layerOverrideLeft = duration;
            overrideReleaseBlend = releaseBlend;
            ApplyStateChanges();
        }

        float currentBlend = -1f, overrideReleaseBlend = -1f;

        /// <summary>
        /// 쓰로틀을 지금 전진 속도 비율에서 다시 시작해 blendTime 동안 슬라이더 값으로 합류
        /// (Cruise 진입 · 리스폰 때 자동 — 슬라이더 위치와 속도가 달라도 출력이 한 번에 튀지 않게).
        /// </summary>
        public void SyncCruiseThrottle()
        {
            float vFwd = body != null ? Vector3.Dot(body.linearVelocity, transform.forward) : 0f;
            throttleMergeFrom = cruiseThrottle = Mathf.Clamp01(Mathf.Max(vFwd, 0f) / SpeedMax);
            throttleMergeT = 0f;
        }

        /// <summary>쓰로틀 1의 속도 = 지금 최고 속력 (PANIC이면 + 보너스).</summary>
        float SpeedMax => Mathf.Max(ship != null ? ship.TopSpeed : 0f, 1f);

        public void ClearTemporaryLayerOverride()
        {
            layerOverrideLeft = 0f;
            ApplyStateChanges();
        }

        /// <summary>
        /// PANIC 자동 회피 (BciLayerLink가 PANIC 동안 계속 부름): hold(s) 동안 AI 위협 회피 · NIL 회피 질의를 켬.
        /// L1 · L2용 (L3는 원래 켜져 있음), 협조 보조 · 오버라이드는 켜지 않음. Barebone에서는 무시하고 false.
        /// </summary>
        public bool SetPanicEvasion(float hold)
        {
            if (!AiSystemsEnabled || hold <= 0f) return false;
            panicEvadeLeft = Mathf.Max(panicEvadeLeft, hold);
            UpdatePanicEvent();
            return true;
        }

        public void ClearPanicEvasion()
        {
            panicEvadeLeft = 0f;
            UpdatePanicEvent();
        }

        void UpdatePanicEvent()
        {
            bool on = PanicEvasionActive;
            if (on == panicEvadeWas) return;
            panicEvadeWas = on;
            Debug.Log(on ? $"[FBW] PANIC 자동 회피 ON ({EffectiveLayer.Label()})" : "[FBW] PANIC 자동 회피 OFF");
            OnPanicEvasionChanged?.Invoke(on);
        }

        public bool InjectAvoidance(Vector3 worldDir, float accel, float duration, bool critical = false, string source = "AI")
        {
            if (worldDir.sqrMagnitude < 1e-6f || duration <= 0f) return false;
            aiAvoidDir = worldDir.normalized;
            aiAvoidAccel = Mathf.Max(accel, 0f);
            aiAvoidLeft = duration;
            aiAvoidCritical = critical;
            Source = source;
            return AiOverrideWeight(critical) >= 0.5f;
        }

        public bool InjectOverride(Vector3 translate, Vector3 rotate, float authority, float duration, bool critical = false, string source = "AI")
        {
            if (duration <= 0f) return false;
            aiT = FbwMath.Clamp1(translate);
            aiR = FbwMath.Clamp1(rotate);
            aiAuth = Mathf.Clamp01(authority);
            aiLeft = duration;
            aiCritical = critical;
            Source = source;
            return AiOverrideWeight(critical) >= 0.5f;
        }

        public void ReportCriticalThreat(float duration, string reason)
        {
            if (duration <= 0f) return;
            bool was = criticalLeft > 0f;
            criticalLeft = Mathf.Max(criticalLeft, duration);
            CriticalReason = reason;
            if (!was) OnCriticalThreat?.Invoke(reason);
        }

        public void ClearAiInjection()
        {
            aiLeft = aiAvoidLeft = 0f;
        }

        /// <summary>AI 오버라이드 가중치 — aiCriticalOnly면 치명적 위협(또는 critical 주입)일 때만.</summary>
        public float AiOverrideWeight(bool criticalHint)
        {
            float w = live.aiOverride;
            bool critOk = criticalLeft > 0f || criticalHint;
            return w * Mathf.Lerp(1f, critOk ? 1f : 0f, Mathf.Clamp01(live.aiCriticalOnly));
        }

        /// <summary>AI 위협 회피 가중치 — aiCriticalOnly면 치명적 위협(또는 criticalHint)일 때만. PANIC 자동 회피면 1.</summary>
        public float AiEvasionWeight(bool criticalHint)
        {
            if (PanicEvasionActive) return 1f;
            bool critOk = criticalLeft > 0f || criticalHint;
            return live.aiEvasion * Mathf.Lerp(1f, critOk ? 1f : 0f, Mathf.Clamp01(live.aiCriticalOnly));
        }

        /// <summary>전술 AI(TacticalAssistBridge)가 이번 틱 쓴 개입 가중치를 알림 — Extreme에서 회전 명령이 듣게.</summary>
        public void ReportAiAuthority(float w) => bridgeAuthority = Mathf.Max(bridgeAuthority, Mathf.Clamp01(w));

        /// <summary>리스폰 · 순간이동: 고도/속도 기억 · AI 주입 초기화.</summary>
        public void ResetState()
        {
            levelActive = false;   // 리스폰 자세에서 다시 잡음
            Cruise.Reset();
            Gcas.Clear();
            ClearAiInjection();
            criticalLeft = 0f;
            SyncCruiseThrottle();
            UpdateGroundSkim(0f, true);   // 리스폰 지점 고도로 바로 (보간 없이)
        }

        // ─────────────────────────────────────────────
        //  파이프라인 (ShipFlight가 부름)
        // ─────────────────────────────────────────────
        public void Tick(float dt)
        {
            if (layerOverrideLeft > 0f) layerOverrideLeft = Mathf.Max(layerOverrideLeft - dt, 0f);
            if (criticalLeft > 0f) criticalLeft = Mathf.Max(criticalLeft - dt, 0f);
            aiLeft = Mathf.Max(aiLeft - dt, 0f);
            aiAvoidLeft = Mathf.Max(aiAvoidLeft - dt, 0f);
            if (panicEvadeLeft > 0f) panicEvadeLeft = Mathf.Max(panicEvadeLeft - dt, 0f);
            UpdatePanicEvent();
            DetectCriticalMissile();
            ApplyStateChanges();
            UpdateGroundSkim(dt, false);

            blendT += dt;
            FbwProfile target = Target();   // 매 틱 다시 읽음 → 인스펙터 실시간 튜닝
            live = blendT >= Blend ? target : FbwProfile.Lerp(blendFrom, target, Mathf.SmoothStep(0f, 1f, blendT / Blend));
            liveStatus = $"{appliedMode} {EffectiveLayer}" + (IsLayerOverridden ? $" (temp {layerOverrideLeft:0.0}s)" : "") +
                         (IsBlending ? $" blend {BlendProgress:0.00}" : "") + (CriticalThreat ? " CRITICAL" : "") +
                         (GcasActive ? $" GCAS {Gcas.Distance:0}m" : "") + (skimActive ? $" SKIM {GroundAltitude:0}m" : "") +
                         (PanicEvasionActive ? " PANIC-EVADE" : "") + (AiSystemsEnabled ? "" : " AI-OFF");
            bridgeAuthority = 0f;

            if (body != null && dt > 0f)
            {
                Vector3 v = body.linearVelocity, a = (v - prevVel) / dt;
                float sp = v.magnitude;
                TurnG = sp > 1f ? (a - v / sp * Vector3.Dot(a, v / sp)).magnitude / 9.81f : 0f;
                prevVel = v;
                if (live.gLimit > 0.001f) liveStatus += $" {TurnG:0.0}g";
            }
        }

        // ─────────────────────────────────────────────
        //  Ground Skim: AGL 히스테리시스 (진입 ≤ enter, 해제 ≥ exit)
        // ─────────────────────────────────────────────
        static readonly RaycastHit[] skimHits = new RaycastHit[4];

        /// <summary>지면 위 고도 (m): 지형 · 수면(GroundProbe)과 아래로 쏜 레이캐스트(World 레이어 메시) 중 가까운 쪽. 없으면 ∞.</summary>
        float MeasureGroundAltitude()
        {
            Vector3 p = body != null ? body.position : transform.position;
            float agl = GroundProbe.AltitudeAgl(p) ?? float.PositiveInfinity;
            float range = Mathf.Max(skimExitAltitude * 2f, 10f);
            int n = Physics.RaycastNonAlloc(p, Vector3.down, skimHits, range, CombatLayers.Mask(CombatLayers.World), QueryTriggerInteraction.Ignore);
            for (int i = 0; i < n; i++)
                if (skimHits[i].collider != null && !skimHits[i].collider.transform.IsChildOf(transform))
                    agl = Mathf.Min(agl, skimHits[i].distance);
            return agl;
        }

        /// <summary>AGL 측정 → 진입 · 해제 판정 → 가중치 보간 (snap이면 보간 없이). Cruise · 꺼짐이면 해제.</summary>
        void UpdateGroundSkim(float dt, bool snap)
        {
            GroundAltitude = MeasureGroundAltitude();
            bool want = skimActive;
            if (!groundSkimEnabled || !SkimAllowedInMode) want = false;
            else if (!skimActive && GroundAltitude <= skimEnterAltitude) want = true;
            else if (skimActive && GroundAltitude >= skimExitAltitude) want = false;
            if (want != skimActive)
            {
                skimActive = want;
                Debug.Log(want ? $"[FBW] Ground Skim ON (AGL {GroundAltitude:0.0} m ≤ {skimEnterAltitude:0})"
                               : $"[FBW] Ground Skim OFF (AGL {GroundAltitude:0.0} m, {appliedMode})");
                OnGroundSkimChanged?.Invoke(want);
            }
            float target = skimActive ? 1f : 0f;
            skimW = snap ? target : Mathf.MoveTowards(skimW, target, dt / Blend);
        }

        /// <summary>수평 고정 가중치 = max(모드의 지평선 고정, Ground Skim).</summary>
        float LevelWeight => Mathf.Max(Mathf.Clamp01(live.worldUp), Mathf.SmoothStep(0f, 1f, skimW));

        // ─────────────────────────────────────────────
        //  롤 고정 자세 (Normal · Ground Skim): 롤 0°, Normal = 요 + 피치(±한계) 스틱 · 마우스, Ground Skim = 피치도 0°
        // ─────────────────────────────────────────────
        bool levelActive;
        float levelYaw, levelPitch, levelEntryRoll, levelEntryPitch, levelEntryPitchAbs, levelT;

        /// <summary>
        /// 이동 · 부스트 명령의 기준 좌표 — 롤 고정이면 롤 없는 기수 (Normal: 헤딩 + 피치, Ground Skim: 수평 헤딩), 그 밖은 기체.
        /// (sway, heave, surge) 명령을 이 회전으로 월드 방향으로.
        /// </summary>
        public Quaternion CommandFrame => levelActive && LevelWeight >= 0.5f ? Quaternion.Euler(-levelPitch, levelYaw, 0f) : transform.rotation;
        /// <summary>목표 헤딩 · 피치 (°, 피치 + = 위). 기체 자세 목표 = (LevelPitch, LevelYaw, 롤 0°).</summary>
        public float LevelYaw => levelYaw;
        public float LevelPitch => levelPitch;
        /// <summary>이동 기준 방향 (월드) — Normal = 목표 기수, Ground Skim = 수평 헤딩, 그 밖은 기수.</summary>
        public Vector3 LookDirection => CommandFrame * Vector3.forward;
        /// <summary>롤 고정 자세 제어 중인가 (Normal · Ground Skim).</summary>
        public bool VirtualLookActive => levelActive && LevelWeight >= 0.5f;
        /// <summary>Ground Skim 중: 피치 입력 차단, 기체 피치 0° (고도는 상승 · 하강으로만).</summary>
        public bool PitchLocked => VirtualLookActive && skimActive;
        /// <summary>Normal 기체 피치가 한계(±normalPitchLimit)에 닿았는가.</summary>
        public bool PitchAtLimit => VirtualLookActive && !skimActive && Mathf.Abs(levelPitch) >= normalPitchLimit - 0.05f;

        /// <summary>지금 자세에서 시작: 헤딩 · 시선 피치는 기수 그대로, 기체 피치 · 롤은 blendTime 동안 0°로 (뒤집혀 들어와도 한 번에 안 뒤집힘).</summary>
        void StartLevel()
        {
            Vector3 f = transform.forward;
            levelYaw = Mathf.Abs(f.y) < 0.999f ? Mathf.Atan2(f.x, f.z) * Mathf.Rad2Deg : transform.eulerAngles.y;
            levelEntryPitch = Mathf.Asin(Mathf.Clamp(f.y, -1f, 1f)) * Mathf.Rad2Deg;
            levelPitch = skimW >= 0.5f ? 0f : levelEntryPitch;   // Ground Skim은 피치 0°
            levelEntryPitchAbs = Mathf.Abs(levelPitch);
            Quaternion noRoll = Quaternion.Euler(-levelEntryPitch, levelYaw, 0f);
            float roll = (Quaternion.Inverse(noRoll) * transform.rotation).eulerAngles.z;
            levelEntryRoll = roll > 180f ? roll - 360f : roll;
            levelT = 0f;
            levelActive = true;
        }

        /// <summary>
        /// 조종사 입력 정리: ① 입력 증폭 (±1 한계 유지)
        /// ② 전투기식 입력 (Cruise, fighterInput 가중치 — 보간 중엔 부드럽게 0으로): 왼쪽 스틱 평행이동 X · Y · Z 전부 차단.
        ///    전진 출력은 쓰로틀 슬라이더 → cruiseThrottle → CruiseAssist (ShapeCommands). 회전(오른쪽 스틱)은 그대로.
        /// </summary>
        public void ShapePilot(ref Vector3 trans, ref Vector3 rot, in PilotCommand c, float dt)
        {
            float g = Mathf.Max(live.inputGain, 1f);
            if (g > 1.0001f)
            {
                trans = FbwMath.Clamp1(trans * g);
                rot = FbwMath.Clamp1(rot * g);
            }
            UpdateThrottle(c, dt);
            float w = Mathf.Clamp01(live.fighterInput);
            if (w > 0.001f) trans *= 1f - w;
            // 수평 고정 (Normal · Ground Skim): 롤 축 입력 → 요 (롤은 안 씀)
            float wu = LevelWeight;
            if (wu > 0.001f && useRollAxisAsYawInNormal)
            {
                rot.y = Mathf.Clamp(rot.y + rot.z * wu, -1f, 1f);
                rot.z *= 1f - wu;
            }
            // Ground Skim: 피치 · 롤 입력 차단 — 고도는 상승 · 하강(heave)으로만
            float sk = Mathf.SmoothStep(0f, 1f, skimW);
            if (sk > 0.001f)
            {
                rot.x *= 1f - sk;
                rot.z *= 1f - sk;
            }
        }

        /// <summary>슬라이더 -1..1 → 0..1 (InverseLerp, 반전), 없으면 debugCruiseThrottle. 진입 합류 중이면 smoothstep으로 섞음.</summary>
        void UpdateThrottle(in PilotCommand c, float dt)
        {
            ThrottleFromSlider = c.hasThrottleSlider;
            float v = c.hasThrottleSlider ? Mathf.InverseLerp(-1f, 1f, c.throttleSliderRaw) : debugCruiseThrottle;
            if (c.hasThrottleSlider && invertThrottleSlider) v = 1f - v;
            ThrottleInput = Mathf.Clamp01(v);
            throttleMergeT += dt;
            cruiseThrottle = throttleMergeT >= Blend
                ? ThrottleInput
                : Mathf.Lerp(throttleMergeFrom, ThrottleInput, Mathf.SmoothStep(0f, 1f, throttleMergeT / Blend));
        }

        public void ShapeCommands(ref Vector3 trans, ref Vector3 rot, Vector3 pilotT, Vector3 pilotR, float dt)
        {
            var s = S;
            Vector3 thrustPos = Vector3.one * 50f, thrustNeg = Vector3.one * 50f;
            float linDrag = 0f;
            if (fbw != null)
            {
                float t = fbw.thrustForce;
                thrustPos = new Vector3(t, t * fbw.mainThrustRatio, t * fbw.mainThrustRatio);
                thrustNeg = new Vector3(t, t, t);
                linDrag = fbw.linDrag * live.linearDamping;
            }

            // 순항 보조
            float throttleSpeed = ThrottleActive ? CruiseTargetSpeed : -1f;
            if (live.autoLevel > 0.001f || live.altitudeHold > 0.001f || live.cruiseSpeedHold > 0.001f || live.terrainFollow > 0.001f
                || throttleSpeed >= 0f)
                Cruise.Apply(ref trans, ref rot, pilotT, pilotR, body, transform, live, s, thrustPos, thrustNeg, linDrag, dt,
                             throttleSpeed, live.fighterInput);
            else
                Cruise.Reset();

            // AI 오버라이드 주입 (조종사가 조작 중인 축은 그대로)
            float injW = 0f;
            if (aiLeft > 0f)
            {
                injW = AiOverrideWeight(aiCritical) * aiAuth;
                if (injW > 0f)
                {
                    trans = FbwMath.BlendFree(trans, aiT, pilotT, injW, s.pilotDeadzone);
                    rot = FbwMath.BlendFree(rot, aiR, pilotR, injW, s.pilotDeadzone);
                }
            }
            AiIntervention = Mathf.Max(injW, bridgeAuthority);
            lastHeave = trans.y;

            // Auto-GCAS
            if (live.gcas > 0.001f)
            {
                Gcas.Sense(body, transform, CommandFrame * trans, s, CombatLayers.Mask(CombatLayers.World));
                // Ground Skim: 고도는 상승 · 하강 키로 바꾸는 게 정상 → 바로 아래 지면은 바닥 높이(+ 하강 속도 여유)까지 GCAS 무시
                // (벽 · 경사면 등 옆 장애물과 바닥 근처 충돌 보호는 그대로)
                // 감지한 지점이 지금 바로 아래 지면보다 높으면(앞쪽 오르막 · 둔덕) 무시하지 않음 — 45° 미만 경사도 '바닥'으로
                // 보던 탓에 고속 스킴 중 앞 언덕으로 GCAS가 꺼져 그대로 박고 기체가 구르던 것
                if (skimActive && Gcas.Active && Gcas.Normal.y > 0.7f && !float.IsInfinity(GroundAltitude))
                {
                    float floor = skimGcasFloor + Mathf.Max(-body.linearVelocity.y, 0f) * skimGcasLead;
                    float groundBelowY = body.position.y - GroundAltitude;
                    bool sameGround = Gcas.Point.y <= groundBelowY + skimSlopeMargin;
                    if (sameGround && GroundAltitude > floor) Gcas.Clear();
                }
                trans = Gcas.ShapeTranslate(trans, CommandFrame, live.gcas);
                rot = Gcas.ShapeRotate(rot, transform, live.gcas * live.gcasRotate, 2.5f);
                if (Gcas.Active && Gcas.TimeToImpact < s.gcasCriticalTtc)
                    ReportCriticalThreat(0.5f, $"GCAS impact in {Gcas.TimeToImpact:0.00} s ({Gcas.Distance:0} m)");
            }
            else Gcas.Clear();

            bool gcasOn = GcasActive;
            if (gcasOn && !gcasWasActive) OnGCASActivated?.Invoke(Gcas.Distance);
            else if (!gcasOn && gcasWasActive) OnGCASDeactivated?.Invoke();
            gcasWasActive = gcasOn;
        }

        /// <param name="rot">이번 틱 최종 회전 명령 (pitch, yaw, roll) — Normal 목표 자세 적분에 씀.</param>
        public void ConfigureFbw(FlyByWire f, Vector3 rot, float dt)
        {
            if (f == null) return;
            var s = S;
            // 롤 고정: 요 = 월드 Y축, 피치 = 스틱 · 마우스 (Ground Skim이면 0°로), 롤 목표는 진입 값 → 0°
            float wu = LevelWeight;
            Quaternion attTarget = Quaternion.identity, heading = transform.rotation;
            Vector3 attRate = Vector3.zero;
            if (wu <= 0.001f) levelActive = false;
            else
            {
                if (!levelActive) StartLevel();
                levelT += dt;
                float k = Mathf.SmoothStep(0f, 1f, levelT / Blend);
                float rateY = f.maxRateDeg.y * f.rateScale * live.rateAuthority;
                float rateP = f.maxRateDeg.x * f.rateScale * live.rateAuthority;
                float yawRate = Mathf.Clamp(rot.y, -1f, 1f) * rateY;
                levelYaw = Mathf.Repeat(levelYaw + yawRate * dt + 180f, 360f) - 180f;
                float pitchBefore = levelPitch;
                if (skimW > 0.001f)
                    levelPitch = Mathf.MoveTowards(levelPitch, 0f, rateP * 0.5f * dt);   // Ground Skim: 기체 피치 0° 고정 (고도는 heave로만)
                else
                {
                    // Normal: 마우스 · 스틱 피치 = 기체 피치 (롤만 0° 고정) — 진입 피치가 한계 밖이면 blendTime 동안 한계로 좁힘
                    float lim = Mathf.Lerp(Mathf.Max(levelEntryPitchAbs, normalPitchLimit), normalPitchLimit, k);
                    levelPitch = Mathf.Clamp(levelPitch + Mathf.Clamp(rot.x, -1f, 1f) * rateP * dt, -lim, lim);
                }
                heading = Quaternion.Euler(-levelPitch, levelYaw, 0f);   // 이동 기준 = 기수 (요 + 피치, 롤 없음)
                attTarget = Quaternion.Euler(-levelPitch, levelYaw, levelEntryRoll * (1f - k));
                // 앞먹임: 요 = 월드 위축, 피치 = 수평 오른쪽 축 (Euler(-p): p 증가 = 기수 올림 = 오른쪽 축 기준 음의 회전)
                float pitchRate = dt > 1e-6f ? (levelPitch - pitchBefore) / dt : 0f;
                Vector3 rightAxis = Quaternion.Euler(0f, levelYaw, 0f) * Vector3.right;
                attRate = (Vector3.up * yawRate - rightAxis * pitchRate) * Mathf.Deg2Rad;
            }
            f.Scales = new FbwAssistScales
            {
                worldUp = wu,
                attitudeTarget = attTarget,
                headingFrame = heading,
                attitudeRate = attRate,
                attitudeOmega = normalAttitudeOmega,
                linDrag = live.linearDamping,
                sasLin = live.lateralDamping,
                attitude = live.attitudeHold,
                rateAuthority = live.rateAuthority,
                // AI가 순간 개입하는 동안은 회전 명령이 회전 속도로 듣게 (Extreme L3)
                rotationAssist = Mathf.Max(live.rotationalDamping, AiIntervention),
                antiSpin = live.antiSpin,
                antiSpinRate = s.antiSpinRate,
                antiSpinGain = s.antiSpinGain,
                antiSpinBase = s.antiSpinBase,
                maxTurnRate = live.gLimit > 0.001f ? ManeuverAccel / Mathf.Max(body.linearVelocity.magnitude, 1f) : float.PositiveInfinity,
            };
        }

        public void ApplyForces(float dt)
        {
            var s = S;
            // Ground Skim = 지면 효과: 중력 상쇄 (Barebone 포함) + 상승 · 하강 입력이 없으면 수직 속도 감쇠
            float sk = Mathf.SmoothStep(0f, 1f, skimW);
            AntiGravity.Apply(body, Mathf.Max(live.antiGravity, sk));
            if (sk > 0.001f && groundEffectDamping > 0f && Mathf.Abs(lastHeave) < s.pilotDeadzone)
                body.AddForce(Vector3.up * (-body.linearVelocity.y * groundEffectDamping * sk), ForceMode.Acceleration);
            AeroAlignment.Apply(body, transform, live.aeroAlignment, s.aeroMinSpeed, dt,
                                live.gLimit > 0.001f ? ManeuverAccel : float.PositiveInfinity);
            if (live.gcas > 0.001f)
            {
                Vector3 a = Gcas.AvoidAccel(body.linearVelocity, s, live.gcas);
                if (a != Vector3.zero) body.AddForce(a, ForceMode.Acceleration);
            }
            if (aiAvoidLeft > 0f)
            {
                float w = AiOverrideWeight(aiAvoidCritical);
                if (w > 0f) body.AddForce(aiAvoidDir * (aiAvoidAccel * w), ForceMode.Acceleration);
            }
        }

        /// <summary>부스트 · 돌진이 장애물 쪽인가.</summary>
        public bool IsBlockingDirection(Vector3 worldDir) => live.gcas > 0.5f && Gcas.IsBlocking(worldDir);

        // ─────────────────────────────────────────────
        FbwProfile Target() => Table.Get(appliedMode, EffectiveLayer);

        /// <summary>모드 · 실제 레이어가 바뀌었으면 지금 값에서 새 목표로 보간 시작 + 이벤트 (인스펙터 변경도 여기서 잡힘).</summary>
        void ApplyStateChanges()
        {
            bool modeChanged = appliedMode != flightMode;
            bool layerChanged = appliedLayer != EffectiveLayer;
            if (!modeChanged && !layerChanged) return;
            // 임시 승격이 끝나 원래 레이어로 돌아가는 보간이면 지정한 반환 시간, 그 밖은 기본 blendTime
            bool releasing = layerChanged && !IsLayerOverridden && overrideReleaseBlend > 0f;
            currentBlend = releasing ? overrideReleaseBlend : -1f;
            if (releasing) overrideReleaseBlend = -1f;
            blendFrom = live;
            blendT = 0f;
            if (modeChanged)
            {
                var old = appliedMode;
                appliedMode = flightMode;
                Cruise.Reset();   // 새 모드에서 고도 · 속도 다시 기억
                if (appliedMode == FlightMode.Barebone)
                {
                    // Barebone: BCI · AI 전부 꺼짐 → PANIC 회피 · 임시 승격 · AI 주입 해제 (조종사가 고른 레이어는 기억)
                    panicEvadeLeft = 0f;
                    layerOverrideLeft = 0f;
                    criticalLeft = 0f;
                    ClearAiInjection();
                    UpdatePanicEvent();
                    if (ship != null) ship.ClearPanicForBarebone();
                }
                if (appliedMode == FlightMode.Cruise && old != FlightMode.Cruise) SyncCruiseThrottle();   // 진입 순간 출력 튐 방지
                Debug.Log($"[FBW] mode {old} → {appliedMode} ({EffectiveLayer})");
                OnFlightModeChanged?.Invoke(appliedMode);
            }
            if (layerChanged)
            {
                appliedLayer = EffectiveLayer;
                Debug.Log($"[FBW] layer → {appliedLayer}" + (IsLayerOverridden ? $" (temporary {layerOverrideLeft:0.0} s)" : ""));
                OnAssistLayerChanged?.Invoke(appliedLayer);
            }
        }

        /// <summary>나를 노리는 미사일이 missileCriticalTtc 안에 오면 치명적 위협.</summary>
        void DetectCriticalMissile()
        {
            if (body == null) return;
            Vector3 pos = body.position, vel = body.linearVelocity;
            foreach (var t in Targetable.All)
            {
                if (t == null || !t.IsMissile || t.faction != Faction.Enemy || !t.IsAlive) continue;
                if (t.Missile == null || t.Missile.target == null || t.Missile.target.transform != transform) continue;
                Vector3 rel = t.Position - pos;
                float dist = rel.magnitude;
                if (dist < 1e-3f) continue;
                float closing = -Vector3.Dot(t.Velocity - vel, rel / dist);
                if (closing <= 1f) continue;
                float ttc = dist / closing;
                if (ttc < S.missileCriticalTtc) ReportCriticalThreat(0.3f, $"missile impact in {ttc:0.00} s ({dist:0} m)");
            }
        }

        // ─────────────────────────────────────────────
        //  Inspector 테스트 (컴포넌트 ⋮ 메뉴, 플레이 중)
        // ─────────────────────────────────────────────
        [ContextMenu("FBW Test/Next Flight Mode")]
        void TestNextMode() => SetFlightMode((FlightMode)(((int)flightMode + 1) % 4));

        [ContextMenu("FBW Test/Next Assist Layer")]
        void TestNextLayer() => SetAssistLayer((AssistLayer)(((int)assistLayer + 1) % 3));

        [ContextMenu("FBW Test/Temporary L3 Override (5 s)")]
        void TestTempL3() => SetTemporaryLayerOverride(AssistLayer.L3_ActiveAI, 5f);

        [ContextMenu("FBW Test/Critical Threat (2 s)")]
        void TestCritical() => ReportCriticalThreat(2f, "inspector test");

        [ContextMenu("FBW Test/AI Avoid Up 30 m/s2 (1 s)")]
        void TestAvoidUp() => Debug.Log($"[FBW] AI avoid up → applied {InjectAvoidance(Vector3.up, 30f, 1f, false, "INSPECTOR")}");

        [ContextMenu("FBW Test/AI Override Roll Right (1 s)")]
        void TestOverrideRoll() => Debug.Log($"[FBW] AI roll right → applied {InjectOverride(Vector3.zero, new Vector3(0f, 0f, 1f), 1f, 1f, false, "INSPECTOR")}");


        [ContextMenu("FBW Test/Clear AI Injection")]
        void TestClear() => ClearAiInjection();
    }
}
