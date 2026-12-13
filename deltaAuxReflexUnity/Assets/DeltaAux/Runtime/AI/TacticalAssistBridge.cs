using System;
using System.Text;
using DeltaAux.Combat;
using DeltaAux.Flight;
using UnityEngine;

namespace DeltaAux.AI
{
    /// <summary>
    /// Layer 2 — 전술 AI 개입 + 입력 블렌딩 (Godot fbw/tactical_assist_bridge.gd). ShipFlight.Assist로 연결된다.
    ///
    ///   조종사 입력 ─┐
    ///                ├─▶ 축별 블렌딩 ─▶ FlyByWire(Layer 1) 6축 목표
    ///   AI 보조 ─────┘        ▲ 유효 개입 가중치 (0..1)
    ///
    /// 규칙
    ///   1) 조종사 우선: 조종사가 데드존 이상 조작 중인 축은 항상 조종사 값 (회피 오버라이드 중에도)
    ///   2) 그 외 축: lerp(pilot, ai, smoothstep(w))
    ///   3) 위협 회피(IsEvading): 지속 시간 동안 w = 1, 끝나면 authorityDecayTime으로 부드럽게 복귀
    ///   4) aiEnabled = false 면 AI 개입 완전 차단
    ///   5) AI 보조 입력은 assistTimeout 동안 갱신이 없으면 만료 (통신 끊김 대비)
    /// 충돌 회피 (안전 채널): 진행 방향으로 기체 크기 구를 쏴서 장애물 쪽 이동 명령만 줄이고 밀어냄. 회전은 안 건드림.
    /// FbwModeController가 있으면: 개입 가중치를 레이어 값(aiAssist · aiOverride)으로 제한하고,
    /// 충돌 회피는 그쪽 Auto-GCAS가 맡음 (AvoidDanger 등 HUD 값은 GCAS 상태를 그대로 보여 줌).
    ///
    /// 축 규약은 ShipFlight와 같은 의미 기준: translate (sway +오른쪽, heave +위, surge +전진),
    /// rotate (pitch +기수 올림, yaw +우선회, roll +우롤).
    /// 외부 UDP(4310) assist_vec은 Godot 규약(yaw · roll + = 왼쪽)을 유지하고 받을 때 바꾼다.
    /// </summary>
    [RequireComponent(typeof(ShipFlight))]
    public sealed class TacticalAssistBridge : MonoBehaviour, IFlightAssist
    {
        [Tooltip("AI 개입 허용. 끄면 모든 AI 입력 무시 (조종사 단독)")]
        public bool aiEnabled = true;
        [Range(0f, 1f)] public float maxAuthority = 0.6f;
        [Range(0f, 0.5f)] public float pilotDeadzone = 0.05f;
        public float evadeHoldTime = 1.2f;
        public float authorityDecayTime = 0.8f;
        public float authorityRiseTime = 0.15f;
        public float assistTimeout = 0.5f;
        [Tooltip("목표 방향과의 각도(rad) → 회전 명령")]
        public float alignGain = 2.5f;
        [Range(0f, 1f)] public float nilMinConfidence = 0.4f;

        [Header("Collision avoidance")]
        public bool avoidEnabled = true;
        [Range(0.3f, 3f)] public float avoidLookahead = 1.2f;
        public float avoidMinDistance = 12f;
        public float avoidProbeRadius = 2.6f;
        [Range(0f, 1f)] public float avoidStrength = 1f;
        public float avoidMinSpeed = 3f;
        [Tooltip("장애물과 유지할 거리 (m)")]
        public float avoidStandoff = 15f;

        [Header("OpenDecider UDP (JSON)")]
        public bool udpEnabled = true;
        public int listenPort = 4310;

        public event Action<string> EvadeStarted;
        public event Action EvadeEnded;
        public event Action<string, string> AssistReceived;
        public event Action<float> AvoidStarted;
        public event Action AvoidEnded;

        // 상태 (HUD · 로그)
        public Vector3 PilotTranslate { get; private set; }
        public Vector3 PilotRotate { get; private set; }
        public bool IsEvading { get; private set; }
        public float EffectiveAuthority { get; private set; }
        public string TaskLabel { get; private set; } = "";
        public float AvoidDanger { get; private set; }
        public float AvoidDistance { get; private set; } = float.PositiveInfinity;
        public Vector3 AvoidNormal { get; private set; }

        ShipFlight ship;
        FlyByWire fbw;
        FbwModeController modes;
        ShipTargeting targeting;
        UdpEndpoint udp;
        Vector3 aiTranslate, aiRotate;
        float aiAuthority, assistLeft, evadeLeft, taskLeft;
        string task = "";
        Vector3 outTranslate;

        void Awake()
        {
            ship = GetComponent<ShipFlight>();
            fbw = GetComponent<FlyByWire>();
            modes = GetComponent<FbwModeController>();
            targeting = GetComponent<ShipTargeting>();
            ship.Assist = this;
            var nil = GetComponent<NilLink>();
            if (nil != null) nil.CommandReceived += ApplyNilCommand;
        }

        void OnEnable()
        {
            if (!udpEnabled) return;
            udp = UdpEndpoint.Listen(listenPort);
            UdpEndpoint.Warn("TacticalAssistBridge", $"127.0.0.1:{listenPort} 바인드", udp);
        }

        void OnDisable()
        {
            udp?.Dispose();
            udp = null;
        }

        // ─── 입력 API ───
        public void SetAiAssist(Vector3 translate, Vector3 rotate, float authority, float hold = -1f, string label = "ASSIST")
        {
            aiTranslate = Clamp1(translate);
            aiRotate = Clamp1(rotate);
            aiAuthority = Mathf.Clamp01(authority);
            assistLeft = hold > 0f ? hold : assistTimeout;
            TaskLabel = label;
        }

        /// <summary>기수를 월드 방향으로 정렬하는 회전 보조.</summary>
        public void SetAssistDirection(Vector3 worldDir, float authority, float hold = -1f, string label = "ALIGN")
            => SetAiAssist(Vector3.zero, AlignRates(worldDir), authority, hold, label);

        /// <summary>위협 회피 오버라이드: duration 동안 가중치 1 (조종사가 조작 중인 축은 여전히 조종사 우선).</summary>
        public void TriggerEvade(Vector3 translate, Vector3 rotate, float duration = -1f, string source = "AI", string label = "EVADE")
        {
            if (!aiEnabled) return;
            float d = duration > 0f ? duration : evadeHoldTime;
            SetAiAssist(translate, rotate, 1f, d, label);
            evadeLeft = d;
            if (IsEvading) return;
            IsEvading = true;
            EvadeStarted?.Invoke(source);
        }

        public void CancelAssist()
        {
            assistLeft = evadeLeft = 0f;
            task = "";
            if (!IsEvading) return;
            IsEvading = false;
            EvadeEnded?.Invoke();
        }

        // ─── 매 물리 틱 (ShipFlight가 FBW 직전에 호출) ───
        public void Blend(Vector3 pilotTranslate, Vector3 pilotRotate, float dt, out Vector3 translate, out Vector3 rotate)
        {
            PilotTranslate = pilotTranslate;
            PilotRotate = pilotRotate;
            PollUdp();
            RunTask(dt);

            assistLeft = Mathf.Max(assistLeft - dt, 0f);
            if (evadeLeft > 0f)
            {
                evadeLeft = Mathf.Max(evadeLeft - dt, 0f);
                if (evadeLeft == 0f && IsEvading)
                {
                    IsEvading = false;
                    EvadeEnded?.Invoke();
                }
            }

            // 모드 × 레이어가 허용하는 정도 (모드 컨트롤러 없으면 1 = 예전과 같음)
            bool gated = modes != null && modes.isActiveAndEnabled;
            float assistW = gated ? modes.AiAssistWeight : 1f;
            float overrideW = gated ? modes.AiOverrideWeight(false) : 1f;
            float target = 0f;
            if (aiEnabled)
            {
                if (IsEvading) target = overrideW;
                else if (assistLeft > 0f) target = Mathf.Min(aiAuthority, maxAuthority) * assistW;
            }
            if (!aiEnabled) EffectiveAuthority = 0f;                          // AI 끔: 즉시 조종사 단독
            else if (IsEvading && target >= 0.999f) EffectiveAuthority = 1f;  // 회피는 즉시 전권
            else
            {
                float tau = target > EffectiveAuthority ? authorityRiseTime : authorityDecayTime;
                EffectiveAuthority += (target - EffectiveAuthority) * (1f - Mathf.Exp(-dt / Mathf.Max(tau, 1e-3f)));
            }
            if (EffectiveAuthority < 0.002f)
            {
                EffectiveAuthority = 0f;
                if (assistLeft <= 0f) TaskLabel = "";
            }

            float w = Mathf.SmoothStep(0f, 1f, EffectiveAuthority);
            if (gated) modes.ReportAiAuthority(w);
            outTranslate = BlendAxes(pilotTranslate, aiTranslate, w);
            rotate = BlendAxes(pilotRotate, aiRotate, w);
            if (gated && modes.HandlesCollision) SyncFromGcas();   // 회피는 Auto-GCAS가 (모드 컨트롤러 파이프라인)
            else
            {
                UpdateAvoidance();
                if (AvoidDanger > 0f) outTranslate = ApplyAvoidance(outTranslate);
            }
            translate = outTranslate;
        }

        Vector3 BlendAxes(Vector3 pilot, Vector3 ai, float w)
        {
            var o = Vector3.zero;
            for (int i = 0; i < 3; i++)
                o[i] = Mathf.Abs(pilot[i]) > pilotDeadzone ? pilot[i] : Mathf.Lerp(pilot[i], ai[i], w);   // 조종사 우선 (축별)
            return o;
        }

        static Vector3 Clamp1(Vector3 v) => new Vector3(Mathf.Clamp(v.x, -1f, 1f), Mathf.Clamp(v.y, -1f, 1f), Mathf.Clamp(v.z, -1f, 1f));

        // ─── 충돌 회피 ───
        void UpdateAvoidance()
        {
            bool was = AvoidDanger > 0f;
            AvoidDanger = 0f;
            AvoidDistance = float.PositiveInfinity;
            if (!avoidEnabled || ship.Body == null)
            {
                if (was) AvoidEnded?.Invoke();
                return;
            }
            Vector3 v = ship.Body.linearVelocity;
            float speed = v.magnitude;
            Vector3 dir;
            if (speed >= avoidMinSpeed) dir = v / speed;
            else
            {
                // 느릴 때: 조종사가 미는 방향 (벽에 붙어서도 계속 미는 경우)
                Vector3 push = transform.TransformDirection(outTranslate);
                if (push.magnitude < 0.1f)
                {
                    if (was) AvoidEnded?.Invoke();
                    return;
                }
                dir = push.normalized;
            }
            float reach = Mathf.Max(speed * avoidLookahead, Mathf.Max(avoidMinDistance, avoidStandoff * 2.6f));
            if (!Physics.SphereCast(ship.Body.position, avoidProbeRadius, dir, out var hit, reach,
                    CombatLayers.Mask(CombatLayers.World), QueryTriggerInteraction.Ignore))
            {
                if (was) AvoidEnded?.Invoke();
                return;
            }
            AvoidDistance = hit.distance;
            Vector3 n = hit.normal.normalized;
            if (Vector3.Dot(n, dir) > 0f) n = -dir;
            AvoidNormal = n;
            float closing = Mathf.Max(speed * -Vector3.Dot(n, dir), 0.1f);
            float byTime = Mathf.Clamp01(1f - AvoidDistance / closing / avoidLookahead);
            float gap = AvoidDistance + avoidProbeRadius;
            float byDist = Mathf.Clamp01(1f - gap / (avoidStandoff * 2.6f));
            AvoidDanger = Mathf.SmoothStep(0f, 1f, Mathf.Max(byTime, byDist));
            if (AvoidDanger > 0f && !was) AvoidStarted?.Invoke(AvoidDistance);
            else if (AvoidDanger <= 0f && was) AvoidEnded?.Invoke();
        }

        /// <summary>
        /// 모드 컨트롤러의 Auto-GCAS 상태를 HUD · 이벤트용 값으로 (지난 틱 감지 결과 — 명령 정리 · 회피 추력은 GCAS가 직접).
        /// </summary>
        void SyncFromGcas()
        {
            bool was = AvoidDanger > 0f;
            var g = modes.Gcas;
            float d = g.Danger * modes.Current.gcas;
            AvoidDanger = avoidEnabled ? d : 0f;
            AvoidDistance = AvoidDanger > 0f ? g.Distance : float.PositiveInfinity;
            AvoidNormal = g.Normal;
            if (AvoidDanger > 0f && !was) AvoidStarted?.Invoke(AvoidDistance);
            else if (AvoidDanger <= 0f && was) AvoidEnded?.Invoke();
        }

        /// <summary>이동 명령에서 장애물 쪽 성분을 줄이고 반대쪽으로 밀어냄.</summary>
        Vector3 ApplyAvoidance(Vector3 t)
        {
            Vector3 nb = transform.InverseTransformDirection(AvoidNormal);   // 로컬 = (sway, heave, surge) 축
            for (int i = 0; i < 3; i++)
            {
                float into = -nb[i] * Mathf.Sign(t[i]);   // >0 이면 장애물 쪽으로 미는 명령
                if (t[i] != 0f && into > 0f) t[i] *= 1f - AvoidDanger * Mathf.Clamp01(into);
            }
            t += nb * (AvoidDanger * avoidStrength);
            return Clamp1(t);
        }

        /// <summary>부스트 · 근접 돌진용: 이 월드 방향으로 가속하면 장애물 쪽인지.</summary>
        public bool IsBlockingDirection(Vector3 worldDir)
            => AvoidDanger > 0.3f && Vector3.Dot(worldDir.normalized, -AvoidNormal) > 0.3f;

        // ─── OpenDecider UDP (JSON) ───
        void PollUdp()
        {
            if (udp == null) return;
            string latest = null;
            foreach (var p in udp.Poll()) latest = Encoding.UTF8.GetString(p);   // 밀린 건 버리고 최신만
            if (latest == null) return;
            var d = MiniJson.ParseObject(latest);
            var v = d.Arr("assist_vec");
            if (v == null || v.Count < 6) return;
            float F(int i) => (float)MiniJson.ToDouble(v[i]);
            var t = new Vector3(F(0), F(1), F(2));
            var r = new Vector3(F(3), -F(4), -F(5));   // Godot 규약 (요 · 롤 + = 왼쪽) → 의미 기준
            float dur = d.F("duration", -1f);
            if (d.Bool("evade")) TriggerEvade(t, r, dur, "UDP", "EVADE");
            else SetAiAssist(t, r, d.F("authority"), dur, "ASSIST");
            AssistReceived?.Invoke("UDP", TaskLabel);
        }

        // ─── NIL "pilot" 세트 응답 → 기동 보조 (1차 매핑) ───
        public void ApplyNilCommand(NilCommand cmd)
        {
            if (!aiEnabled || cmd.set != "pilot") return;   // 전술 세트는 ThreatAdvisor가 처리
            string man = cmd.Choice("maneuver", "none");
            if (man == "none" || cmd.Value("maneuver.confidence") < nilMinConfidence) return;
            float urg = Mathf.Clamp01(cmd.Value("urgency.value", 0.6f));
            float amount = Mathf.Clamp(cmd.Value("amount.value", 45f), 10f, 180f);
            float mag = 0.45f + 0.55f * urg;
            float auth = Mathf.Clamp01(0.55f + 0.45f * urg);
            Vector3 rates = MaxRatesDeg();
            float surge = cmd.Choice("speed", "keep") switch { "faster" => 0.7f, "boost" => 1f, "slower" => -0.6f, _ => 0f };
            switch (man)
            {
                case "turn_left":
                case "turn_right":
                    float sy = man == "turn_right" ? 1f : -1f;
                    StartRates(new Vector3(0, 0, surge), new Vector3(0, sy * mag, 0), amount / (rates.y * mag), auth, man);
                    break;
                case "climb":
                case "descend":
                    float sp = man == "climb" ? 1f : -1f;
                    StartRates(new Vector3(0, 0, surge), new Vector3(sp * mag, 0, 0), Mathf.Clamp(amount, 10f, 60f) / (rates.x * mag), auth, man);
                    break;
                case "roll":
                    StartRates(Vector3.zero, new Vector3(0, 0, -mag), 360f / (rates.z * mag), auth, man);   // Godot: 좌롤
                    break;
                case "evade_left":
                case "evade_right":
                    float sx = man == "evade_left" ? -1f : 1f;
                    // 조종사처럼 A/D + 부스트: 기수는 그대로, 옆으로 (조종사가 부스트 중이면 부스트 생략)
                    float d = evadeHoldTime * (0.7f + 0.6f * urg);
                    TriggerEvade(new Vector3(sx, 0, 0), Vector3.zero, d, "NIL", man);
                    ship.RequestAiBoost(new Vector3(sx, 0, 0), Mathf.Min(d, 0.8f));
                    break;
                case "level":
                    task = "level";
                    taskLeft = 2f;
                    TaskLabel = man;
                    aiAuthority = auth;
                    break;
                case "attack":
                    task = "align";
                    taskLeft = 2.5f;
                    TaskLabel = man;
                    aiAuthority = auth;
                    break;
            }
            AssistReceived?.Invoke("NIL", man);
        }

        void StartRates(Vector3 translate, Vector3 rotate, float duration, float auth, string label)
        {
            task = "rates";
            taskLeft = Mathf.Clamp(duration, 0.2f, 4f);
            SetAiAssist(translate, rotate, auth, taskLeft, label);
        }

        /// <summary>매 틱 다시 계산하는 보조 (수평 복귀, 표적 정렬).</summary>
        void RunTask(float dt)
        {
            if (task == "") return;
            taskLeft -= dt;
            if (taskLeft <= 0f)
            {
                task = "";
                return;
            }
            if (task == "level")
            {
                // 롤 0, 기수 수평: 오른쪽 날개가 올라간 정도 / 기수가 올라간 정도
                float roll = Mathf.Atan2(transform.right.y, transform.up.y);
                float pitch = Mathf.Asin(Mathf.Clamp(transform.forward.y, -1f, 1f));
                // 날개가 올라가 있으면(좌롤 상태) 우롤(+)로, 기수가 올라가 있으면 내림(-)으로
                SetAiAssist(Vector3.zero, Clamp1(new Vector3(-pitch * alignGain, 0f, roll * alignGain)), aiAuthority, 0.2f, "level");
            }
            else if (task == "align" && targeting != null && Targetable.Valid(targeting.LockTarget))
            {
                Vector3 aim = targeting.HasLead ? targeting.LeadPoint : targeting.LockTarget.Position;
                SetAssistDirection((aim - transform.position).normalized, aiAuthority, 0.2f, "attack");
            }
        }

        /// <summary>월드 방향으로 기수를 돌리는 회전 명령 (의미 기준: +yaw 오른쪽, +pitch 위).</summary>
        Vector3 AlignRates(Vector3 worldDir)
        {
            if (worldDir.sqrMagnitude < 1e-6f) return Vector3.zero;
            Vector3 d = transform.InverseTransformDirection(worldDir.normalized);   // +Z 전방
            float yaw = Mathf.Atan2(d.x, d.z);
            float pitch = Mathf.Atan2(d.y, Mathf.Sqrt(d.x * d.x + d.z * d.z));
            return Clamp1(new Vector3(pitch * alignGain, yaw * alignGain, 0f));
        }

        Vector3 MaxRatesDeg() => fbw != null ? fbw.maxRateDeg * fbw.rateScale : new Vector3(196f, 200f, 237f);

        /// <summary>HUD 요약: "AVOID 20m  AI 0.85 EVADE_LEFT" / "AI OFF" / "".</summary>
        public string Status()
        {
            var parts = new System.Collections.Generic.List<string>();
            if (AvoidDanger > 0f) parts.Add($"<color=#ffcc44>AVOID {AvoidDistance:0}m</color>");
            if (!aiEnabled) parts.Add("AI OFF");
            else if (EffectiveAuthority > 0.01f) parts.Add($"AI {EffectiveAuthority:0.00} {TaskLabel.ToUpperInvariant()}");
            return string.Join("  ", parts);
        }
    }
}
