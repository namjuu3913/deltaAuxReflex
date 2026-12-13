using System;
using System.Collections.Generic;
using DeltaAux.Combat;
using DeltaAux.Flight;
using UnityEngine;

namespace DeltaAux.AI
{
    /// <summary>회피 판단 기록 (세션 로그 ai_decision).</summary>
    public sealed class ThreatDecision
    {
        public string text;
        public float evadeProb, urgency, rttMs, ttc, threshold;
        public bool evade, pilotShift;
        public string basis;
        public Vector3 dir;
        /// <summary>판단 대상 미사일 (세션 로그 — AI 회피가 걸린 미사일의 결과 집계).</summary>
        public MissileBase missile;
    }

    /// <summary>급회피 실행 기록 (세션 로그 ai_break). 다단 기동은 단계마다 하나씩.</summary>
    public sealed class BreakInfo
    {
        public bool executed;
        public string reason = "", armedBy = "", basis = "";
        /// <summary>ttc = 실행 순간 최근접점까지 시간 (s), plannedTtc = 계획 시점.</summary>
        public float dist, ttc, plannedTtc;
        /// <summary>회피 계획 ("C", "B+C", "A(terrain)+B", "C+B", "single") 과 단계 (0 = 노치 시작, 1~3 = 기동).</summary>
        public string plan = "";
        public int stage;
        public Vector3 dir;
    }

    /// <summary>회피 수단: A 노칭 · 지형 은폐, B 채프/플레어, C 다단 기동.</summary>
    [Flags]
    public enum EvasionMeans { None = 0, Notch = 1, Countermeasure = 2, Jink = 4 }

    public enum EvasionStyle
    {
        /// <summary>레이어별 단계적 회피 (L1 C, L2 B+C, L3 A+B 또는 C+B).</summary>
        Layered,
        /// <summary>예전 방식 (충돌 직전 1회 급회피) — 비교 · 검증용.</summary>
        SingleBreak,
    }

    /// <summary>
    /// 전술 AI 자동 회피 (Godot fbw/threat_advisor.gd에서 시작).
    ///   위협이 있으면 queryInterval마다 가장 위험한 미사일(충돌까지 시간 최소)을 영어 상황 문장(말 + 숫자)으로
    ///   NIL "tactical" 세트에 묻고, evade_now.prob ≥ 문턱이면 그 미사일을 arm (L4 조종사 무반응이면 NIL 없이 arm).
    ///   arm된 미사일은 끝날 때까지 상태를 유지하고(한 번 시작한 회피를 다시 하지 않음), 매 물리 스텝
    ///   최근접점까지 시간(CPA, 상대 속도 기준)으로 레이어별 회피를 진행 (RunLayered 참고).
    ///   — 실측(SAM 16케이스): 충돌 직전 1회 측면 급회피는 지령 유도 15g SAM에 거의 다 맞음 (근접신관은 최근접점에서 기폭).
    /// 분담: "지금 피할지 / 얼마나 급한지"는 모델, "어느 쪽으로 · 언제"는 기하.
    /// 조종사 우선: 조종사가 부스트 중이면 개입 안 함 (L1 근거가 있으면 예외 — ShipFlight.PilotBlocksAiBoost).
    /// L3: 문턱 · 급회피 시점을 EEG 준비도만큼 당김. L4: 조종사 무반응이면 NIL 없이 arm.
    /// 문장에는 EEG 근거가 있을 때만 그 사실을 덧붙임 (평소 문장은 그대로 → 실측 문턱 0.55 유지).
    ///
    /// FBW 모드 × 레이어 (FbwModeController가 있으면):
    ///   · NIL(OpenDecider)에 묻고 arm하는 건 L3(LLM + NIL), 또는 L1 · L2에서 PANIC 자동 회피 중일 때만 (FbwModeController.EvasionPermitted)
    ///     — L1 평시 = AI 없음, L2 평시 = LLM만. Barebone은 PANIC 자체가 없어 항상 안 함
    ///   · Cruise: 부스트로 위 · 아래 · 왼쪽 · 오른쪽만 (전후 없음, 미리 미는 회피 없음 — 비행기처럼 날다가 순간 회피)
    ///   · 그 밖의 모드: 예전처럼 6방향
    ///   · 급회피 순간을 치명적 위협으로 알림 → 치명적 위협 전용(aiCriticalOnly) 프로필도 회피
    ///   · 지면에 가까우면 아래 제외 (GroundProbe), GCAS가 막는 방향 제외
    ///
    /// 지상 방공 (ThreatManager 위협 목록에서 — 센서에 잡힌 것만):
    ///   · MANPADS: IRST(RWR 통합)가 발사 화염을 잡는 순간 NIL 응답을 기다리지 않고 arm + 즉시 플레어 (반사 반응),
    ///     계획 = 플레어 반복 + 다단 급선회 (L1 = 급선회만). IR이라 노치 · 지형 하강은 안 씀. NIL 문장에도 MANPADS · IRST 감지를 밝힘.
    ///   · 대공포(SPAAG, aaaJinkEnabled — 기본 끔): 사선 안(레이더 사격 = RWR "AAA", 광학 사격 = 근접 탄을 봄)이면 aaaJinkInterval마다
    ///     사선에 수직으로 좌우 번갈아 짧은 부스트 (Jink) — 탄 비행 시간 동안 위치를 바꿔 1차 리드를 빗나가게. 채프 · 플레어는 안 씀.
    /// </summary>
    [DefaultExecutionOrder(-44)]
    public sealed class ThreatAdvisor : MonoBehaviour
    {
        public bool advise = true;
        [Tooltip("위협이 있을 때 질의 간격 (s)")]
        public float queryInterval = 0.35f;
        [Range(0f, 1f)] public float evadeThreshold = 0.55f;
        public float maxEvadeTime = 2f;
        [Tooltip("이 고도(m)보다 낮으면 하강 회피 제외 (지형이 있을 때 — 지금은 없음)")]
        public float lowAltitude = 70f;
        [Tooltip("이 거리 안의 미사일만 판단 · 회피 (노치를 할 시간이 있게 넉넉히)")]
        public float maxRange = 8000f;

        [Header("Evasion")]
        public EvasionStyle style = EvasionStyle.Layered;
        [Tooltip("SingleBreak 방식: 충돌까지 이 시간(s) 이하가 되면 급회피 1회")]
        public float breakTtc = 0.2f;
        [Tooltip("SingleBreak 방식: 급회피 부스트 유지 시간 (s)")]
        public float breakHold = 0.5f;

        [Header("C: 다단 기동")]
        [Tooltip("1번째 기동을 반전 시점보다 이만큼(s) 먼저 — 미사일이 한쪽으로 따라오게")]
        public float jinkLead = 0.5f;
        [Tooltip("반전 시점(최근접점까지 s) 범위 — 실제 값은 2×부스트 속도 ÷ 미사일 가용 횡가속")]
        public float jinkReversalMin = 0.3f, jinkReversalMax = 1.2f;
        [Tooltip("마지막(직각) 기동 시점 = 반전 시점 × 이 값")]
        [Range(0.1f, 0.9f)] public float finalJinkFraction = 0.4f;
        public float finalJinkHold = 0.45f;

        [Header("A: 노칭 · 지형 은폐 (L3)")]
        [Tooltip("충돌까지 이 시간(s) 이상 남아야 노치 (지형 엄폐물이 있으면 시간과 무관)")]
        public float notchMinTti = 2.5f;
        [Tooltip("지형 뒤로 숨으려고 내려갈 수 있는 최대 깊이 (m)")]
        public float coverMaxDescent = 400f;
        public float coverStep = 50f;
        [Tooltip("지형에 가려지는 고도보다 이만큼 더 내려감 (m)")]
        public float coverMargin = 25f;
        [Tooltip("지면 위 최소 고도 (m)")]
        public float minClearance = 60f;
        public float notchSteerGain = 2.5f;

        [Header("막판 구제 (예상 최근접 거리 기반)")]
        [Tooltip("충돌까지 이 시간(s) 안에 예상 최근접 거리가 구제 반경(BCI: CALM 40 m / FOCUS 30 m) 안이면 — 조종사가 조작 중이어도 — 바로 회피")]
        public float rescueTti = 1.8f;
        [Tooltip("조종사가 직접 기동 중이고 예상 최근접 거리가 이보다 넓으면(m) AI 회피를 보류 (조종사 회피 존중)")]
        public float respectRadius = 50f;
        [Tooltip("피격 직전 구간: 충돌까지 이 시간(s) 안 + 구제 반경 안이면 AI 회피 부스트 · 채프가 조종사 입력보다 우선")]
        public float criticalTti = 1.5f;
        [Tooltip("피격 직전 우선권 유지 시간 (s, 0.5 ~ 1.0)")]
        [Range(0.5f, 1f)] public float criticalPriorityTime = 0.8f;
        [Tooltip("조종사가 이만큼 좌우(또는 상하)로 밀고 있으면 그 방향을 첫 회피 방향으로")]
        [Range(0.1f, 1f)] public float pilotDirMin = 0.3f;

        [Header("B: 채프 · 플레어")]
        [Tooltip("6DoF(호버링)에서 채프 직후 이 거리(m) 이상 옆으로 빠져나옴 (근접신관 반경 30 m)")]
        public float chaffEscapeDistance = 36f;
        [Tooltip("노치 중 채프 간격 (s)")]
        public float cmRepeat = 1.2f;
        public int maxBursts = 4;
        [Range(0f, 1f)] public float preEvadeStrength = 0f;
        public float escapeMainWeight = 1f;
        [Range(0f, 1f)] public float escapeAwayPenalty = 0.6f;
        [Tooltip("회피 결정 유효 시간 (s)")]
        public float armTime = 3f;

        [Header("D: 지상 방공 (대공포 · MANPADS)")]
        [Tooltip("대공포 사선 안이면 AI가 측면 요동(Jink)으로 회피. 기본 끔 — 대공포는 조종사가 직접 피함 (ThreatManager 경보 · RWR AAA는 그대로)")]
        public bool aaaJinkEnabled = false;
        [Tooltip("요동 간격 (s) — 탄 비행 시간(1~2 s)보다 짧게")]
        public float aaaJinkInterval = 0.9f;
        [Tooltip("요동 간격 무작위 폭 (± s) — 일정하면 사수가 박자를 읽음")]
        public float aaaJinkJitter = 0.25f;
        [Tooltip("요동 부스트 유지 시간 (s)")]
        public float aaaJinkHold = 0.4f;
        [Tooltip("MANPADS 발사를 IRST가 잡으면 NIL을 기다리지 않고 바로 arm + 플레어")]
        public bool manpadsReflex = true;
        [Tooltip("MANPADS 회피 중 플레어 반복 간격 (s)")]
        public float manpadsFlareRepeat = 0.6f;
        [Tooltip("MANPADS 하나당 최대 플레어 묶음 수")]
        public int manpadsMaxFlares = 5;

        public event Action<ThreatDecision> Decision;
        public event Action<BreakInfo> BreakExecuted;
        /// <summary>지상 방공 반사 반응 ("manpads_irst" = MANPADS 발사 감지 → arm + 플레어, "aaa_jink" = 대공포 사선 요동) · 위협원.</summary>
        public event Action<string, Transform> AirDefenseReaction;
        /// <summary>진단: 대공포 요동 횟수 · MANPADS 반사 arm 횟수.</summary>
        public int AaaJinkCount { get; private set; }
        public int ManpadsReflexCount { get; private set; }

        public ThreatDecision LastDecision { get; private set; }
        /// <summary>마지막으로 고른 회피 계획 ("C", "B+C", "A(terrain)+B", "C+B" …).</summary>
        public string LastPlan { get; private set; } = "";
        /// <summary>진단: 지금 회피 중인(가장 급한) 미사일의 최근접점까지 시간 (없으면 -1), arm된 미사일 수.</summary>
        public float ActiveTgo { get; private set; } = -1f;
        public int ArmedCount => armed.Count;
        /// <summary>진단: 가장 급한 미사일의 예상 최근접 거리 (m, 없으면 -1), 마지막 판정 ("respect" = 조종사 회피 존중으로 보류).</summary>
        public float ActiveCpa { get; private set; } = -1f;
        public string RescueState { get; private set; } = "";
        /// <summary>막판 구제 반경 (BCI 상태: FOCUS 30 m, 그 밖 40 m).</summary>
        public float RescueRadius => bci != null ? bci.RescueRadius : 40f;
        public string DebugState => dbgArmed == null ? "" : $"{dbgArmed.plan} st{dbgArmed.stage} tJ1={dbgJ1:0.00} tRev={dbgRev:0.00}";
        Armed dbgArmed;
        float dbgJ1, dbgRev;

        /// <summary>지면 위 고도 (m). 지형이 없으면 무한대 — 새 맵이 생기면 맵 쪽이 채움.</summary>
        public Func<float> AltitudeProvider { get; set; }

        sealed class Threat
        {
            public MissileBase missile;
            public float dist, closing, ttc;
            public Vector3 losLocal;
            public int count;
            public string text;
        }

        /// <summary>회피를 건 미사일 하나의 상태 — 미사일이 끝나거나 지나갈 때까지 유지.</summary>
        sealed class Armed
        {
            public MissileBase missile;
            public float until, urg;
            public string by;
            public EvasionMeans means;
            public string plan = "";
            public bool started, notching, fallback;
            /// <summary>재락온: 유도가 끊겼다(채프 · 은폐) 다시 잡힘 → 그 순간 남은 시간에 맞춰 다단 기동.</summary>
            public bool wasGuided = true, reacquired;
            public float reacqTgo;
            /// <summary>재락온 때 남은 시간에 맞춘 다단 기동 일정 (sJ1 ≤ 0 = 정상 일정) — 그 다단 기동이 끝날 때까지 유지.</summary>
            public float sJ1 = -1f, sRev, sJ3;
            public bool priorityGranted;
            public int stage, cmCount;
            public Vector3 dir0, dir1;
            public float nextCm, coverDescent, targetY;
        }

        ShipFlight ship;
        PlayerHull hull;
        NilLink link;
        TacticalAssistBridge bridge;
        OverrideLayers layers;
        BCIStateReceiver eeg;
        FbwModeController modes;
        CountermeasureDispenser dispenser;
        BciLayerLink bci;
        ThreatManager threatMgr;
        Targetable self;
        float left, time, nextAaaJink;
        int aaaSide = 1;
        readonly System.Random jinkRng = new System.Random(4242);
        readonly List<MissileBase> drop = new List<MissileBase>();
        readonly Dictionary<uint, Threat> pending = new Dictionary<uint, Threat>();
        readonly Dictionary<MissileBase, Armed> armed = new Dictionary<MissileBase, Armed>();

        /// <summary>지면 위 고도 (AltitudeProvider, 없으면 지형 · 수면 기준 GroundProbe, 지형 밖이면 ∞).</summary>
        float Altitude => AltitudeProvider != null ? AltitudeProvider() : GroundProbe.AltitudeAgl(transform.position) ?? float.PositiveInfinity;

        bool Gated => modes != null && modes.isActiveAndEnabled;
        /// <summary>지금 모드 × 레이어가 AI 회피를 아예 허용하지 않음 (L1 · L2 평시, Barebone). 치명적 위협 전용 · PANIC 회피는 허용으로 봄.</summary>
        bool LayerForbids => Gated && !modes.EvasionPermitted;
        bool CruiseEvasion => Gated && modes.Mode == FlightMode.Cruise;

        void Awake()
        {
            ship = GetComponent<ShipFlight>();
            hull = GetComponent<PlayerHull>();
            link = GetComponent<NilLink>();
            bridge = GetComponent<TacticalAssistBridge>();
            layers = GetComponent<OverrideLayers>();
            eeg = GetComponent<BCIStateReceiver>();
            modes = GetComponent<FbwModeController>();
            dispenser = GetComponent<CountermeasureDispenser>();
            self = GetComponent<Targetable>();
            bci = GetComponent<BciLayerLink>();
            threatMgr = GetComponent<ThreatManager>();
            if (bci == null) bci = gameObject.AddComponent<BciLayerLink>();   // BCI 상태 × 레이어 연동 (없던 씬에도)
            if (link != null) link.CommandReceived += OnResult;
        }

        void FixedUpdate()
        {
            float dt = Time.fixedDeltaTime;
            time += dt;
            if (!advise || bridge == null || !bridge.aiEnabled) return;
            if (LayerForbids)
            {
                armed.Clear();   // 레이어를 내리면 걸어 둔 회피도 취소
                return;
            }
            ArmIfPilotFrozen();
            ArmRescue();
            ReactAirDefense();
            Execute();
            left -= dt;
            if (left > 0f) return;
            var threat = MostDangerous();
            if (threat == null) return;
            left = queryInterval;
            if (link == null || !link.HasSet("tactical")) return;
            uint id = link.SendCommand(threat.text, null, "tactical");
            if (id == 0) return;
            pending[id] = threat;
            if (pending.Count > 16)   // 응답이 안 온 오래된 요청 정리
            {
                uint oldest = uint.MaxValue;
                foreach (var k in pending.Keys) oldest = Math.Min(oldest, k);
                pending.Remove(oldest);
            }
        }

        /// <summary>나를 노리는 미사일 중 충돌까지 시간이 가장 짧은 것.</summary>
        Threat MostDangerous()
        {
            Threat best = null;
            int n = 0;
            Vector3 v = ship.Body.linearVelocity;
            foreach (var t in Targetable.All)
            {
                if (!t.IsMissile || t.faction != Faction.Enemy || !t.IsAlive) continue;
                var m = t.Missile;
                if (m.target == null || m.target.transform != transform) continue;
                if (!RwrSymbols.MissileShown(m, threatMgr)) continue;   // MANPADS: IRST가 화염을 잡기 전엔 모름
                Vector3 rel = m.transform.position - transform.position;
                float dist = rel.magnitude;
                if (dist > maxRange || dist < 0.1f) continue;
                n++;
                Vector3 los = rel / dist;
                float closing = -Vector3.Dot(m.Velocity - v, los);
                float ttc = closing > 1f ? dist / closing : 99f;
                if (best == null || ttc < best.ttc)
                    best = new Threat { missile = m, dist = dist, closing = closing, ttc = ttc, losLocal = ship.ToCommandLocal(los) };
            }
            if (best == null) return null;
            best.count = n;
            best.text = Describe(best);
            return best;
        }

        /// <summary>
        /// 영어 상황 문장. nano 모델은 숫자만으로는 거리를 구분 못 해서 말 표현을 함께 넣는다
        /// (말+숫자. nano: 멀다 0.16 … 임박 0.59 / small FP8 "Is the missile about to hit us right now?": 멀다 0.1 · 접근 0.3~0.5 · 근접 0.7 · 임박 0.85).
        /// </summary>
        string Describe(Threat t)
        {
            Vector3 l = t.losLocal;   // +X 오른쪽, +Y 위, +Z 앞
            float ang = Mathf.Atan2(l.x, l.z) * Mathf.Rad2Deg;   // 앞 0, 오른쪽 +90 (시계 방향)
            int clock = ((Mathf.RoundToInt(ang / 30f) - 1) % 12 + 12) % 12 + 1;
            string elev = l.y > 0.25f ? "slightly high" : l.y < -0.25f ? "slightly low" : "level";
            float ttc = t.ttc;
            string words = ttc > 15f ? "far away, no danger yet"
                : ttc > 5f ? "approaching, a few seconds left"
                : ttc > 1.5f ? "close, about to hit" : "right on us, impact imminent";
            string what = t.missile != null && t.missile.Category == ThreatCategory.MANPADS_IR
                ? "Shoulder-launched heat-seeking missile (MANPADS) launch detected by IRST, inbound"
                : "Missile inbound";
            var s = $"{what} from {clock} o'clock, {elev}, {words} ({t.dist:0} m, impact in {Mathf.Min(ttc, 99f):0.0} s).";
            if (t.count > 1) s += $" {t.count} missiles tracking us.";
            if (!float.IsInfinity(Altitude)) s += $" Altitude {Altitude:0} m.";
            if (hull != null) s += $" Hull {hull.Hull / hull.maxHull * 100f:0}%.";
            if (layers != null && layers.PilotUnresponsive())
                s += $" The pilot has not reacted to the warning ({layers.FreezeBasis()}).";
            if (eeg != null && eeg.CanJustifyOverride)
                s += $" The pilot is panicking (EEG-verified: panic {eeg.OverrideLevel:0.00} for {eeg.OverrideHeldS:0.0} s) and may not react in time.";
            return s;
        }

        void OnResult(NilCommand cmd)
        {
            if (cmd.set != "tactical") return;
            pending.TryGetValue(cmd.id, out var threat);
            pending.Remove(cmd.id);
            float p = cmd.Value("evade_now.prob");
            float urg = cmd.Value("time_left.value", 0.5f);
            bool pilotShift = ship.PilotBlocksAiBoost();
            float baseThr = bci != null && bci.linkEnabled ? bci.EvadeThreshold : evadeThreshold;   // BCI: FOCUS 0.70 / CALM 0.55 / PANIC 0.35
            float thr = layers != null ? layers.EffectiveEvadeThreshold(baseThr) : baseThr;   // + EEG 준비도
            bool go = p >= thr && threat != null && threat.missile != null && !threat.missile.Done && !pilotShift;
            var info = new ThreatDecision
            {
                text = cmd.text, evadeProb = p, urgency = urg, rttMs = cmd.rttMs, ttc = threat?.ttc ?? -1f,
                evade = go, pilotShift = pilotShift, threshold = thr, basis = Basis(),
                missile = threat?.missile,
            };
            if (go)
            {
                Escape(threat.losLocal, urg, out var translate, out var dirLocal);
                if (preEvadeStrength > 0.01f && !CruiseEvasion)   // Cruise는 부스트만. 0이면 오버라이드 자체를 걸지 않음 (빈 명령으로 권한만 가져가지 않게)
                    bridge.TriggerEvade(translate * preEvadeStrength, Vector3.zero,
                        Mathf.Clamp(threat.ttc + 0.4f, 0.6f, maxEvadeTime), "TACTICAL", "AUTO_EVADE");
                info.dir = translate;
                if (armed.TryGetValue(threat.missile, out var prev))
                {
                    prev.until = Mathf.Max(prev.until, time + armTime);   // 진행 중인 회피 상태는 그대로
                    prev.urg = Mathf.Max(prev.urg, urg);
                }
                else armed[threat.missile] = new Armed { missile = threat.missile, until = time + armTime, urg = urg, by = "nil", wasGuided = Guided(threat.missile) };
            }
            LastDecision = info;
            Decision?.Invoke(info);
        }

        // ─────────────────────────────────────────────
        //  회피 실행 (매 물리 스텝)
        // ─────────────────────────────────────────────

        /// <summary>
        /// 미사일 대 기체 기하. 충돌까지 시간 = 거리 ÷ 접근 속도 (비례항법의 표준 time-to-go).
        /// 직선 최근접점 시간(CPA)은 쓰지 않음 — 발사 직후 상승 · 선회 중에는 "곧 최근접점(수 km 거리)"으로 나와
        /// 회피가 한참 일찍 끝나 버림 (실측). 멀어지는 중이면 음수.
        /// </summary>
        struct Geometry
        {
            public float dist, closing, tgo;
            /// <summary>예상 최근접 거리 (m) — 지금 상대 위치 · 속도 그대로 갈 때. 이미 지났으면 지금 거리.</summary>
            public float cpa;
            public Vector3 losLocal;
        }

        Geometry Measure(MissileBase m)
        {
            Vector3 r = m.transform.position - transform.position;
            Vector3 vr = m.Velocity - ship.Body.linearVelocity;
            float dist = r.magnitude;
            float closing = -Vector3.Dot(vr, r / Mathf.Max(dist, 0.01f));
            float vv = vr.sqrMagnitude;
            float tc = vv > 1f ? -Vector3.Dot(r, vr) / vv : 0f;
            return new Geometry
            {
                dist = dist,
                closing = closing,
                cpa = tc > 0f ? (r + vr * tc).magnitude : dist,
                tgo = closing > 1f ? dist / closing : closing < -1f ? -1f : float.PositiveInfinity,
                losLocal = ship.ToCommandLocal(r / Mathf.Max(dist, 0.01f)),
            };
        }

        void Execute()
        {
            if (armed.Count == 0) return;
            drop.Clear();
            Armed active = null;
            Geometry ag = default;
            foreach (var kv in armed)
            {
                var a = kv.Value;
                var m = a.missile;
                bool targetsUs = m != null && !m.Done && m.target != null && m.target.transform == transform;
                if (m == null || m.Done || (!a.started && !targetsUs) || (!a.started && a.by == "nil" && time > a.until))
                {
                    drop.Add(kv.Key);
                    continue;
                }
                var g = Measure(m);
                if (a.started && g.tgo < -0.3f) { drop.Add(kv.Key); continue; }   // 지나감
                if (g.tgo < 0f) continue;
                if (active == null || g.tgo < ag.tgo) { active = a; ag = g; }
            }
            foreach (var k in drop) armed.Remove(k);
            ActiveTgo = active != null ? ag.tgo : -1f;
            ActiveCpa = active != null ? ag.cpa : -1f;
            if (active == null) return;

            // 조종사 회피 존중: 막판 구간인데 조종사가 직접 기동 중이고 예상 최근접 거리가 넉넉하면 아직 시작하지 않음
            if (!active.started && ag.tgo <= rescueTti && ag.cpa > respectRadius && PilotManeuvering())
            {
                RescueState = "respect";
                return;
            }
            // 피격 직전 구간: 짧게 AI 회피 부스트 · 채프가 조종사 부스트 · 이동 스틱보다 우선 (Auto-GCAS처럼)
            if (!active.priorityGranted && ag.tgo <= criticalTti && ag.cpa <= RescueRadius)
            {
                active.priorityGranted = true;
                ship.GrantAiPriority(criticalPriorityTime);
                RescueState = "critical";
            }
            if (bci != null && bci.PanicPriority) ship.GrantAiPriority(0.25f);   // PANIC 승격 중: AI 회피 우선
            if (style == EvasionStyle.SingleBreak) RunSingleBreak(active, ag);
            else RunLayered(active, ag);
        }

        /// <summary>예전 방식 (비교용): 충돌 breakTtc 전 급회피 1회. 미사일당 한 번만 (재 arm으로 두 번 하지 않음).</summary>
        void RunSingleBreak(Armed a, Geometry g)
        {
            if (a.stage > 0) return;
            float bttc = layers != null ? layers.EffectiveBreakTtc(breakTtc) : breakTtc;   // L3 EEG 준비도
            if (g.tgo > bttc) return;
            a.started = true;
            a.stage = 1;
            a.plan = "single";
            var dir = PreferredEscape(g, a);
            Boost(a, g, dir, breakHold, false, bttc);
        }

        /// <summary>
        /// 레이어별 단계적 회피:
        ///   L1  C       — 다단 기동만
        ///   L2  B + C   — 다단 기동 + 채프(IR이면 플레어) 자동 살포. 비행 경로는 안 뺏음
        ///   L3  A + B   — 근처 지형 엄폐물이 있거나 시간 여유(TTI ≥ notchMinTti)가 있으면 레이더 시선에 수직(빔)으로 꺾고
        ///                 (+ 지형 뒤로 급강하) 채프 — 빔이면 채프와 기체의 도플러가 같아 레이더가 채프로 넘어감 (실측: 빔일 때만 넘어감),
        ///                 배경이 지면이면 도플러 노치로 바로 놓침
        ///       C + B   — 너무 가까움 (꺾을 시간 없음) 또는 경로를 꺾을 수 없음
        ///       A + B 중에도 유도가 끊기지 않은 채 다단 기동 시점이 오면 C로 이어감 (예비)
        /// L1 · L2는 평시 회피 없음 — PANIC 자동 회피 중일 때만 위 계획대로 (aiCriticalOnly 프로필은 치명적 위협 때만).
        /// </summary>
        void RunLayered(Armed a, Geometry g)
        {
            var m = a.missile;
            if (!a.started) ChooseMeans(a, g);   // 기동을 시작하기 전까지는 상황에 따라 다시 고름 (L3)
            Timing(m, out float tJ1, out float tRev, out float tJ3);
            bool guided = Guided(m);

            // 재락온 감지: 회피를 시작한 뒤 유도가 끊겼다가 다시 잡힘 → 다단 기동을 지금 남은 시간에 맞춰 바로
            if (a.started && guided && !a.wasGuided && g.tgo > 0f)
            {
                a.reacquired = true;
                a.reacqTgo = g.tgo;
                a.sJ1 = -1f;
                if (a.stage >= 3 || a.stage == 0) a.stage = 0;   // 이미 끝난 다단 기동은 새로
                a.fallback = true;
                a.means |= EvasionMeans.Jink;
                if (!a.plan.Contains("+R")) a.plan += "+R";
                if ((a.means & EvasionMeans.Countermeasure) != 0) DropCountermeasure(a, 0f);
            }
            a.wasGuided = guided;
            if (a.reacquired && a.stage == 0 && a.sJ1 <= 0f && a.reacqTgo < tJ1)
            {
                // 남은 시간이 정상 일정보다 짧음: 1번째는 지금, 반전은 남은 시간의 절반(미사일이 1번째를 따라올 시간), 마지막은 그 비율대로.
                // 이 일정은 이번 다단 기동이 끝날 때까지 고정 (단계마다 다시 계산하면 반전이 1번째 바로 뒤에 붙어 버림)
                a.sJ1 = a.reacqTgo + 0.02f;
                a.sRev = Mathf.Min(tRev, a.reacqTgo * 0.5f);
                a.sJ3 = a.sRev * finalJinkFraction;
            }
            if (a.sJ1 > 0f)
            {
                tJ1 = a.sJ1;
                tRev = a.sRev;
                tJ3 = a.sJ3;
                if (a.stage >= 3) a.sJ1 = -1f;   // 끝남 → 다음 재락온은 새로 계산
            }
            dbgArmed = a; dbgJ1 = tJ1; dbgRev = tRev;

            if ((a.means & EvasionMeans.Notch) != 0 && !a.fallback)
            {
                if (guided && g.tgo <= tJ1)
                {
                    a.fallback = true;   // 노치 · 은폐가 아직 안 통함 → 다단 기동으로
                    a.means |= EvasionMeans.Jink;
                    a.plan += "+C";
                }
                else
                {
                    SteerNotch(a, g);
                    if ((a.means & EvasionMeans.Countermeasure) != 0 && time >= a.nextCm && a.cmCount < maxBursts && NotchSettled(a, m))
                    {
                        DropCountermeasure(a, cmRepeat);
                        if (!CruiseEvasion) ChaffEscape(a, g);   // 6DoF(호버링): 채프 구름에서 바로 옆으로 빠져나옴
                    }
                    return;
                }
            }
            if (IsManpads(m) && (a.means & EvasionMeans.Countermeasure) != 0 && time >= a.nextCm && a.cmCount < manpadsMaxFlares)
                DropCountermeasure(a, manpadsFlareRepeat);   // 짧은 비행 시간 동안 플레어를 계속 (전이 기회 ↑)
            if ((a.means & EvasionMeans.Jink) != 0) RunJinks(a, g, tJ1, tRev, tJ3);
        }

        static bool IsManpads(MissileBase m) => m != null && m.Category == ThreatCategory.MANPADS_IR;

        // ── D: 지상 방공 ──

        /// <summary>
        /// ThreatManager 위협 중 MANPADS(IRST 감지) → 바로 arm + 플레어, 대공포 사격(AAA) → 측면 요동.
        /// 레이어가 AI 회피를 막으면 FixedUpdate에서 이미 빠져나감.
        /// </summary>
        void ReactAirDefense()
        {
            if (threatMgr == null) return;
            bool aaa = false;
            ThreatInfo aaaTh = default;
            var list = threatMgr.Threats;
            for (int i = 0; i < list.Count; i++)
            {
                var th = list[i];
                if (th.Category == ThreatCategory.MANPADS_IR)
                {
                    var m = th.Missile;
                    if (!manpadsReflex || m == null || m.Done || armed.ContainsKey(m) || m.target == null || m.target.transform != transform) continue;
                    armed[m] = new Armed { missile = m, until = time + armTime, urg = 1f, by = "irst", wasGuided = Guided(m) };
                    ManpadsReflexCount++;
                    if (dispenser != null && dispenser.DropFlare()) armed[m].cmCount++;
                    armed[m].nextCm = time + manpadsFlareRepeat;
                    CombatLog.Post($"<color=#ffaa33>IRST: MANPADS LAUNCH</color>  {th.Distance:0} m  → FLARE + BREAK");
                    AirDefenseReaction?.Invoke("manpads_irst", th.ThreatSource);
                }
                else if ((th.Category == ThreatCategory.AAA_Radar || th.Category == ThreatCategory.AAA_Optical)
                         && !float.IsInfinity(th.TimeToImpact) && (!aaa || th.Urgency > aaaTh.Urgency))
                {
                    aaa = true;   // 사격 중 (락온만이면 TTI = ∞)
                    aaaTh = th;
                }
            }
            if (aaa && aaaJinkEnabled) RunAaaJink(aaaTh);
        }

        /// <summary>대공포 사선 측면 요동: 사선(수평)에 수직으로 좌우 번갈아 짧은 부스트. 박자는 무작위로 흔듦.</summary>
        void RunAaaJink(ThreatInfo th)
        {
            if (time < nextAaaJink) return;
            nextAaaJink = time + aaaJinkInterval + ((float)jinkRng.NextDouble() * 2f - 1f) * aaaJinkJitter;
            Vector3 los = th.WorldDirection;
            Vector3 side = Vector3.Cross(Vector3.up, los);
            if (side.sqrMagnitude < 1e-4f) side = transform.right;   // 바로 위/아래
            side = side.normalized * aaaSide;
            aaaSide = -aaaSide;
            Vector3 local = ship.ToCommandLocal(side);
            if (Blocked(local)) local = -local;
            if (Gated) modes.ReportCriticalThreat(aaaJinkHold + 0.2f, $"AAA line of fire ({th.Distance:0} m)");
            bool pilot = ship.PilotBlocksAiBoost();
            bool ok = !pilot && ship.RequestAiBoost(local, aaaJinkHold, false);
            if (ok) AaaJinkCount++;
            AirDefenseReaction?.Invoke("aaa_jink", th.ThreatSource);
            BreakExecuted?.Invoke(new BreakInfo
            {
                executed = ok, reason = ok ? "aaa_jink" : pilot ? "pilot_shift" : "fbw_layer", dist = th.Distance, ttc = th.TimeToImpact,
                plannedTtc = th.TimeToImpact, armedBy = th.DetectedBy.ToString().ToLowerInvariant(), basis = Basis(), plan = "J(AAA)", stage = 0, dir = local,
            });
        }

        /// <summary>
        /// 다단 기동 시점 — 반전(2번째) 시점 tRev = 상대 속도 변화(2 × boostSpeed) ÷ 미사일 가용 횡가속:
        /// 미사일이 이 시간 안에는 반전을 다 따라오지 못함 (빗나감이 가장 커지는 때). 1번째는 그보다 jinkLead 앞(미사일이 한쪽으로 따라오게),
        /// 3번째(직각)는 tRev × finalJinkFraction.
        /// </summary>
        void Timing(MissileBase m, out float tJ1, out float tRev, out float tJ3)
        {
            float aM = m is MissileController mc && mc.data != null ? Mathf.Max(mc.AvailableG * 9.81f, 20f) : 30f * 9.81f;
            float dvRel = 2f * ship.AiEvasionBoostSpeed * ship.Bio.ThrustMultiplier();
            tRev = Mathf.Clamp(dvRel / aM, jinkReversalMin, jinkReversalMax);
            tJ1 = tRev + jinkLead;
            tJ3 = tRev * finalJinkFraction;
        }

        void RunJinks(Armed a, Geometry g, float tJ1, float tRev, float tJ3)
        {
            bool useCm = (a.means & EvasionMeans.Countermeasure) != 0;
            if (a.stage == 0 && g.tgo <= tJ1)
            {
                a.started = true;
                var d0 = PreferredEscape(g, a);
                a.dir0 = d0;
                if (g.tgo <= tRev)
                {
                    // 늦게 arm됨: 반전할 시간이 없음 → 한 번 크게, 바로 마지막 단계로
                    Boost(a, g, d0, tRev - tJ3 + 0.15f, true, tRev);
                    a.stage = 2;
                }
                else
                {
                    Boost(a, g, d0, tJ1 - tRev + 0.15f, true, tJ1);
                    a.stage = 1;
                }
                if (useCm) DropCountermeasure(a, 0f);
                return;
            }
            if (a.stage == 1 && g.tgo <= tRev)
            {
                Vector3 d1 = -a.dir0;   // 반전: 미사일이 따라오던 쪽의 반대 (상대 속도 변화 2배)
                if ((d1 == Vector3.down && Altitude < lowAltitude) || Blocked(d1))
                    d1 = ChooseEscape(g.losLocal, CruiseEvasion, Altitude >= lowAltitude, d => d == a.dir0 || d == -a.dir0 || Blocked(d));
                a.dir1 = d1;
                Boost(a, g, d1, tRev - tJ3 + 0.15f, true, tRev);
                a.stage = 2;
                if (useCm) DropCountermeasure(a, 0f);
                return;
            }
            if (a.stage == 2 && g.tgo <= tJ3)
            {
                // 마지막: 앞의 두 방향과 직각 (미사일이 대응할 시간 없음)
                Vector3 d2 = ChooseEscape(g.losLocal, CruiseEvasion, Altitude >= lowAltitude,
                    d => d == a.dir0 || d == -a.dir0 || d == a.dir1 || d == -a.dir1 || Blocked(d));
                Boost(a, g, d2, finalJinkHold, true, tJ3);
                a.stage = 3;
            }
        }

        /// <summary>
        /// 채프 직후 이탈 (Normal · 호버링 L3): 레이더 시선에 수직(빔 — 도플러는 채프와 같게 유지)으로 회피 부스트,
        /// chaffEscapeDistance(30 m) 이상 벗어날 만큼 유지 → 레이더가 채프로 넘어간 뒤 미사일이 채프 쪽으로 가도 기체는 반경 밖.
        /// </summary>
        void ChaffEscape(Armed a, Geometry g)
        {
            Vector3 radar = RadarOrigin(a.missile);
            Vector3 losH = Vector3.ProjectOnPlane(transform.position - radar, Vector3.up);
            if (losH.sqrMagnitude < 1f) losH = transform.forward;
            Vector3 beam = Vector3.Cross(Vector3.up, losH.normalized);
            Vector3 v = ship.Body.linearVelocity;
            if (v.sqrMagnitude > 4f ? Vector3.Dot(beam, v) < 0f : Vector3.Dot(beam, transform.right) < 0f) beam = -beam;   // 가던 쪽 (정지면 오른쪽)
            if (Blocked(ship.ToCommandLocal(beam))) beam = -beam;
            float speed = Mathf.Max(ship.AiEvasionBoostSpeed * ship.Bio.ThrustMultiplier(), 1f);
            float hold = chaffEscapeDistance / speed + 0.15f;
            if (Gated) modes.ReportCriticalThreat(hold, "chaff escape");
            bool ok = !ship.PilotBlocksAiBoost() && ship.RequestAiBoost(ship.ToCommandLocal(beam), hold, true);
            BreakExecuted?.Invoke(new BreakInfo
            {
                executed = ok, reason = ok ? "chaff_escape" : "fbw_layer", dist = g.dist, ttc = g.tgo, plannedTtc = g.tgo,
                armedBy = a.by, basis = Basis(), plan = a.plan, stage = 0, dir = ship.ToCommandLocal(beam),
            });
        }

        bool Blocked(Vector3 localDir) => Gated && modes.IsBlockingDirection(ship.FromCommandLocal(localDir));

        void Boost(Armed a, Geometry g, Vector3 dirLocal, float hold, bool full, float planned)
        {
            if (Gated) modes.ReportCriticalThreat(hold + 0.2f, $"missile evasion: impact in {g.tgo:0.00} s ({g.dist:0} m)");
            bool ok = !ship.PilotBlocksAiBoost() && ship.RequestAiBoost(dirLocal, hold, full);
            string reason = ok ? "" : ship.PilotBlocksAiBoost() ? "pilot_shift" : "fbw_layer";
            BreakExecuted?.Invoke(new BreakInfo
            {
                executed = ok, reason = reason, dist = g.dist, ttc = g.tgo, plannedTtc = planned, armedBy = a.by,
                basis = Basis(), plan = a.plan, stage = a.stage + 1, dir = dirLocal,
            });
        }

        // ── A: 노칭 · 지형 은폐 ──

        void ChooseMeans(Armed a, Geometry g)
        {
            var layer = Gated ? modes.EffectiveLayer : AssistLayer.L2_Coop;   // FBW 모드가 없으면 경로는 안 뺏는 L2
            if (IsManpads(a.missile))
            {
                // 적외선: 노치 · 지형 하강은 소용없음 → 플레어 + 다단 급선회 (L1은 급선회만)
                a.means = layer == AssistLayer.L1_Minimal ? EvasionMeans.Jink : EvasionMeans.Jink | EvasionMeans.Countermeasure;
                a.plan = layer == AssistLayer.L1_Minimal ? "C(IR)" : "B+C(IR)";
                LastPlan = a.plan;
                return;
            }
            switch (layer)
            {
                case AssistLayer.L1_Minimal:
                    a.means = EvasionMeans.Jink;
                    a.plan = "C";
                    break;
                case AssistLayer.L2_Coop:
                    a.means = EvasionMeans.Jink | EvasionMeans.Countermeasure;
                    a.plan = "B+C";
                    break;
                default:
                    bool canSteer = Gated && modes.AiOverrideWeight(false) >= 0.5f;
                    float descent = 0f;
                    bool cover = canSteer && FindCover(a.missile, out descent);
                    bool hasTime = canSteer && g.tgo >= notchMinTti;
                    if (cover || hasTime)
                    {
                        a.means = EvasionMeans.Notch | EvasionMeans.Countermeasure;
                        a.plan = cover ? "A(terrain)+B" : GroundBackdrop(a.missile) ? "A(notch)+B" : "A(beam)+B";
                        a.coverDescent = descent;
                        a.targetY = transform.position.y - descent;
                    }
                    else
                    {
                        a.means = EvasionMeans.Jink | EvasionMeans.Countermeasure;
                        a.plan = "C+B";
                    }
                    break;
            }
            LastPlan = a.plan;
        }

        /// <summary>지금 나를 실제로 유도 중인가 (탐색기 · 지령 유도 추적. 기억 외삽 · 표적 상실이면 아님).</summary>
        static bool Guided(MissileBase m)
        {
            if (m is MissileController mc)
                return mc.target != null && (mc.Source == GuidanceSource.Datalink || mc.Source == GuidanceSource.Seeker);
            return m.target != null;
        }

        /// <summary>추적 레이더 위치: 지령 유도면 포대 레이더, 아니면 미사일 탐색기.</summary>
        static Vector3 RadarOrigin(MissileBase m) =>
            m is MissileController mc && mc.datalink != null ? mc.datalink.Origin : m.transform.position;

        /// <summary>레이더가 볼 때 내 뒤가 지면 (도플러 노치가 통하는 조건 — 지상 레이더가 올려다보면 하늘이라 안 통함).</summary>
        bool GroundBackdrop(MissileBase m)
        {
            if (!(m is MissileController mc) || mc.datalink == null || self == null) return false;
            return mc.datalink.Evaluate(self).groundBackdrop;
        }

        /// <summary>
        /// coverMaxDescent 안에서 내려가면 레이더와 나 사이에 지형(World · Default)이 끼는가 → 내려갈 깊이 (여유 coverMargin 포함).
        /// 최소 지면 고도 minClearance 아래로는 안 내려감.
        /// </summary>
        bool FindCover(MissileBase m, out float descent)
        {
            descent = 0f;
            Vector3 radar = RadarOrigin(m);
            Vector3 me = transform.position;
            Vector3 dir = (me - radar).normalized;
            Vector3 start = radar + dir * 30f;   // 포대 자체 구조물은 빼고
            int mask = (1 << 0) | CombatLayers.Mask(CombatLayers.World);
            float agl = Altitude;
            for (float h = coverStep; h <= coverMaxDescent; h += coverStep)
            {
                if (agl - h < minClearance) break;
                if (Physics.Linecast(start, me + Vector3.down * h, mask, QueryTriggerInteraction.Ignore))
                {
                    descent = Mathf.Min(h + coverMargin, agl - minClearance);
                    return true;
                }
            }
            return false;
        }

        /// <summary>레이더 시선에 수직(빔) + 은폐 고도로 경로를 꺾음 (L3 경로 오버라이드, 조종사가 잡은 축은 조종사 우선).</summary>
        void SteerNotch(Armed a, Geometry g)
        {
            if (!Gated) return;
            Vector3 radar = RadarOrigin(a.missile);
            Vector3 losH = Vector3.ProjectOnPlane(transform.position - radar, Vector3.up);
            if (losH.sqrMagnitude < 1f) losH = transform.forward;
            Vector3 beam = Vector3.Cross(Vector3.up, losH.normalized);
            Vector3 v = ship.Body.linearVelocity;
            Vector3 refDir = v.sqrMagnitude > 25f ? v : transform.forward;
            if (Vector3.Dot(beam, refDir) < 0f) beam = -beam;   // 지금 가는 쪽에 가까운 빔
            Vector3 want = beam;
            if (a.coverDescent > 0f)
                want += Vector3.up * Mathf.Clamp((a.targetY - transform.position.y) / 150f, -0.7f, 0.3f);
            want.Normalize();
            if (!a.notching)
            {
                a.notching = true;
                a.started = true;
                BreakExecuted?.Invoke(new BreakInfo
                {
                    executed = true, dist = g.dist, ttc = g.tgo, plannedTtc = g.tgo, armedBy = a.by, basis = Basis(),
                    plan = a.plan, stage = 0, reason = a.coverDescent > 0f ? $"dive {a.coverDescent:0} m" : "beam",
                });
            }
            if (CruiseEvasion)
            {
                modes.InjectOverride(Vector3.zero, FbwMath.AlignRates(transform, want, notchSteerGain), 1f, 0.25f, false, "NOTCH");
                modes.Cruise.Reset();   // 끝난 뒤 새 고도에서 다시 기억 (옛 고도로 올라가 다시 노출되지 않게)
            }
            else
            {
                modes.InjectOverride(ship.ToCommandLocal(want), Vector3.zero, 1f, 0.25f, false, "NOTCH");
            }
        }

        /// <summary>노치(시선 속도 ≈ 0) 또는 은폐 고도에 거의 도달 — 채프가 같은 도플러 셀에 남을 때.</summary>
        bool NotchSettled(Armed a, MissileBase m)
        {
            Vector3 radar = RadarOrigin(m);
            Vector3 los = (transform.position - radar).normalized;
            float radial = Mathf.Abs(Vector3.Dot(ship.Body.linearVelocity, los));
            return radial < 60f || (a.coverDescent > 0f && transform.position.y - a.targetY < 40f);
        }

        // ── B: 채프 (레이더 · 지령 유도) / 플레어 (적외선) ──

        void DropCountermeasure(Armed a, float repeat)
        {
            a.nextCm = time + repeat;
            if (dispenser == null) return;
            bool ir = a.missile is MissileController mc && mc.data != null && mc.data.seeker == SeekerType.InfraRed;
            if (ir ? dispenser.DropFlare() : dispenser.DropChaff()) a.cmCount++;
        }

        /// <summary>조종사가 직접 회피 기동 중 (이동 입력 또는 부스트).</summary>
        bool PilotManeuvering()
        {
            var c = ship.Command;
            return c.Translation.magnitude >= pilotDirMin || ship.IsPilotBoostHeld;
        }

        /// <summary>
        /// 첫 회피 방향: 조종사가 좌우(없으면 상하)로 밀고 있으면 그 방향 (조작감 이질감 ↓) — 미사일 시선과 거의 같은 축이거나
        /// GCAS가 막거나 지면 가까운 아래면 제외하고 기하 선택.
        /// </summary>
        Vector3 PreferredEscape(Geometry g, Armed a)
        {
            var c = ship.Command;
            Vector3 p = Mathf.Abs(c.sway) >= pilotDirMin ? Vector3.right * Mathf.Sign(c.sway)
                : Mathf.Abs(c.heave) >= pilotDirMin ? Vector3.up * Mathf.Sign(c.heave) : Vector3.zero;
            if (p != Vector3.zero && Mathf.Abs(Vector3.Dot(p, g.losLocal)) < 0.8f && !Blocked(p)
                && !(p == Vector3.down && Altitude < lowAltitude))
                return p;
            Escape(g.losLocal, a.urg, out _, out var d);
            return d;
        }

        /// <summary>
        /// 막판 구제: 조종사가 조작 중이어도, 충돌까지 rescueTti 안에 예상 최근접 거리가 구제 반경 안이면
        /// "피하려 하지만 못 피하는 상태"로 보고 바로 arm (현재 레이어의 회피 실행).
        /// </summary>
        void ArmRescue()
        {
            float radius = RescueRadius;
            foreach (var t in Targetable.All)
            {
                if (t == null || !t.IsMissile || t.faction != Faction.Enemy || !t.IsAlive) continue;
                var m = t.Missile;
                if (m == null || m.Done || m.target == null || m.target.transform != transform || armed.ContainsKey(m)) continue;
                var g = Measure(m);
                if (g.tgo <= 0f || g.tgo > rescueTti || g.cpa > radius) continue;
                armed[m] = new Armed { missile = m, until = time + armTime, urg = 1f, by = "rescue", wasGuided = Guided(m) };
                RescueState = "rescue";
            }
        }

        /// <summary>L4: 조종사 무반응이면 NIL 판단 없이 가장 위험한 미사일에 회피를 걸어 둠.</summary>
        void ArmIfPilotFrozen()
        {
            if (layers == null || !layers.PilotUnresponsive()) return;
            var t = MostDangerous();
            if (t == null || armed.ContainsKey(t.missile)) return;
            armed[t.missile] = new Armed { missile = t.missile, until = time + armTime, urg = 1f, by = "pilot_freeze", wasGuided = Guided(t.missile) };
        }

        string Basis()
        {
            string b = layers != null ? layers.Describe() : "";
            if (Gated) b += $" fbw={modes.Mode}/{modes.EffectiveLayer}" + (modes.PanicEvasionActive ? "+panic" : "");
            return b.Trim();
        }

        /// <summary>
        /// 회피 방향: 조종사가 누를 수 있는 6방향 중 미사일 시선에 가장 수직(= 미사일이 따라오기 어려운)이면서
        /// 추력이 센 쪽. 점수 = 가중치 × (1 − |방향·시선|) × (1 − 멀어지는 성분 감점). 기수는 돌리지 않음.
        /// </summary>
        void Escape(Vector3 losLocal, float urg, out Vector3 translate, out Vector3 dirLocal)
        {
            bool allowDown = Altitude >= lowAltitude;
            Func<Vector3, bool> blocked = null;
            if (Gated) blocked = d => modes.IsBlockingDirection(ship.FromCommandLocal(d));
            Vector3 best = ChooseEscape(losLocal, CruiseEvasion, allowDown, blocked, escapeMainWeight, escapeAwayPenalty);
            float mag = 0.6f + 0.4f * Mathf.Clamp01(urg);
            translate = best * mag;   // 로컬 = (sway, heave, surge)
            dirLocal = best;
        }

        static readonly Vector3[] AllDirs = { Vector3.forward, Vector3.back, Vector3.left, Vector3.right, Vector3.up, Vector3.down };
        static readonly Vector3[] CruiseDirs = { Vector3.left, Vector3.right, Vector3.up, Vector3.down };

        /// <summary>
        /// 회피 방향 고르기 (로컬). cruise = 위 · 아래 · 왼쪽 · 오른쪽만. allowDown = 지면이 충분히 멀다.
        /// blocked = GCAS가 막는 방향 (있으면 제외, 모두 막히면 막힘 무시).
        /// </summary>
        public static Vector3 ChooseEscape(Vector3 losLocal, bool cruise, bool allowDown, Func<Vector3, bool> blocked,
                                           float mainWeight = 1f, float awayPenalty = 0.6f)
        {
            var dirs = cruise ? CruiseDirs : AllDirs;
            for (int pass = 0; pass < 2; pass++)
            {
                Vector3 best = Vector3.zero;
                float bestScore = -1f;
                foreach (var d in dirs)
                {
                    if (d == Vector3.down && !allowDown) continue;
                    if (pass == 0 && blocked != null && blocked(d)) continue;
                    float w = d == Vector3.forward || d == Vector3.up ? mainWeight : 1f;   // 메인 스러스터 쪽
                    float dot = Vector3.Dot(d, losLocal);
                    float score = w * (1f - Mathf.Abs(dot)) * (1f - awayPenalty * Mathf.Max(0f, -dot));
                    if (score > bestScore)
                    {
                        bestScore = score;
                        best = d;
                    }
                }
                if (best != Vector3.zero) return best;
            }
            return cruise ? Vector3.up : Vector3.right;
        }
    }
}
