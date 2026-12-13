using System;
using System.Text;
using DeltaAux.Combat;
using DeltaAux.Flight;
using UnityEngine;

namespace DeltaAux.AI
{
    /// <summary>
    /// Layer 2 — tactical AI intervention + input blending (Godot fbw/tactical_assist_bridge.gd). Connected via ShipFlight.Assist.
    ///
    ///   pilot input ─┐
    ///                ├─▶ per-axis blending ─▶ FlyByWire (Layer 1) 6-axis target
    ///   AI assist ───┘        ▲ effective intervention weight (0..1)
    ///
    /// Rules
    ///   1) pilot first: axes the pilot is moving beyond the deadzone always take the pilot's value (even during evade overrides)
    ///   2) other axes: lerp(pilot, ai, smoothstep(w))
    ///   3) threat evasion (IsEvading): w = 1 for the duration, then returns smoothly over authorityDecayTime
    ///   4) aiEnabled = false blocks AI intervention entirely
    ///   5) AI assist input expires if not refreshed within assistTimeout (in case the link drops)
    /// Collision avoidance (safety channel): casts a ship-sized sphere along the direction of travel and only reduces / pushes back translation toward obstacles. Rotation is untouched.
    /// With an FbwModeController present: the intervention weight is capped by the layer values (aiAssist · aiOverride),
    /// and collision avoidance is handled by its Auto-GCAS (HUD values like AvoidDanger show the GCAS state as-is).
    ///
    /// Axis convention is the same semantic one as ShipFlight: translate (sway +right, heave +up, surge +forward),
    /// rotate (pitch +nose up, yaw +right turn, roll +right roll).
    /// External UDP (4310) assist_vec keeps the Godot convention (yaw · roll + = left) and is converted on receipt.
    /// </summary>
    [RequireComponent(typeof(ShipFlight))]
    public sealed class TacticalAssistBridge : MonoBehaviour, IFlightAssist
    {
        [Tooltip("Allow AI intervention. Off = ignore all AI input (pilot only)")]
        public bool aiEnabled = true;
        [Range(0f, 1f)] public float maxAuthority = 0.6f;
        [Range(0f, 0.5f)] public float pilotDeadzone = 0.05f;
        public float evadeHoldTime = 1.2f;
        public float authorityDecayTime = 0.8f;
        public float authorityRiseTime = 0.15f;
        public float assistTimeout = 0.5f;
        [Tooltip("Angle to the target direction (rad) → rotation command")]
        public float alignGain = 2.5f;
        [Range(0f, 1f)] public float nilMinConfidence = 0.4f;

        [Header("Collision avoidance")]
        public bool avoidEnabled = true;
        [Range(0.3f, 3f)] public float avoidLookahead = 1.2f;
        public float avoidMinDistance = 12f;
        public float avoidProbeRadius = 2.6f;
        [Range(0f, 1f)] public float avoidStrength = 1f;
        public float avoidMinSpeed = 3f;
        [Tooltip("Distance to keep from obstacles (m)")]
        public float avoidStandoff = 15f;

        [Header("OpenDecider UDP (JSON)")]
        public bool udpEnabled = true;
        public int listenPort = 4310;

        public event Action<string> EvadeStarted;
        public event Action EvadeEnded;
        public event Action<string, string> AssistReceived;
        public event Action<float> AvoidStarted;
        public event Action AvoidEnded;

        // state (HUD · log)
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
            UdpEndpoint.Warn("TacticalAssistBridge", $"bind 127.0.0.1:{listenPort}", udp);
        }

        void OnDisable()
        {
            udp?.Dispose();
            udp = null;
        }

        // ─── Input API ───
        public void SetAiAssist(Vector3 translate, Vector3 rotate, float authority, float hold = -1f, string label = "ASSIST")
        {
            aiTranslate = Clamp1(translate);
            aiRotate = Clamp1(rotate);
            aiAuthority = Mathf.Clamp01(authority);
            assistLeft = hold > 0f ? hold : assistTimeout;
            TaskLabel = label;
        }

        /// <summary>Rotation assist that aligns the nose with a world direction.</summary>
        public void SetAssistDirection(Vector3 worldDir, float authority, float hold = -1f, string label = "ALIGN")
            => SetAiAssist(Vector3.zero, AlignRates(worldDir), authority, hold, label);

        /// <summary>Threat evade override: weight 1 for duration (axes the pilot is moving still go to the pilot).</summary>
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

        // ─── Every physics tick (called by ShipFlight right before the FBW) ───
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

            // how much the mode × layer allows (1 without a mode controller = same as before)
            bool gated = modes != null && modes.isActiveAndEnabled;
            float assistW = gated ? modes.AiAssistWeight : 1f;
            float overrideW = gated ? modes.AiOverrideWeight(false) : 1f;
            float target = 0f;
            if (aiEnabled)
            {
                if (IsEvading) target = overrideW;
                else if (assistLeft > 0f) target = Mathf.Min(aiAuthority, maxAuthority) * assistW;
            }
            if (!aiEnabled) EffectiveAuthority = 0f;                          // AI off: pilot only, immediately
            else if (IsEvading && target >= 0.999f) EffectiveAuthority = 1f;  // evasion gets full authority immediately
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
            if (gated && modes.HandlesCollision) SyncFromGcas();   // avoidance handled by Auto-GCAS (mode controller pipeline)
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
                o[i] = Mathf.Abs(pilot[i]) > pilotDeadzone ? pilot[i] : Mathf.Lerp(pilot[i], ai[i], w);   // pilot first (per axis)
            return o;
        }

        static Vector3 Clamp1(Vector3 v) => new Vector3(Mathf.Clamp(v.x, -1f, 1f), Mathf.Clamp(v.y, -1f, 1f), Mathf.Clamp(v.z, -1f, 1f));

        // ─── Collision avoidance ───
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
                // when slow: the direction the pilot is pushing (in case they keep pushing while touching a wall)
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
        /// Converts the mode controller's Auto-GCAS state into values for the HUD · events (last tick's detection — command trimming · evade thrust are done by GCAS directly).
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

        /// <summary>Reduces the obstacle-ward component of the translation command and pushes back the other way.</summary>
        Vector3 ApplyAvoidance(Vector3 t)
        {
            Vector3 nb = transform.InverseTransformDirection(AvoidNormal);   // local = (sway, heave, surge) axes
            for (int i = 0; i < 3; i++)
            {
                float into = -nb[i] * Mathf.Sign(t[i]);   // > 0 means a command pushing toward the obstacle
                if (t[i] != 0f && into > 0f) t[i] *= 1f - AvoidDanger * Mathf.Clamp01(into);
            }
            t += nb * (AvoidDanger * avoidStrength);
            return Clamp1(t);
        }

        /// <summary>For boost · close-in charges: whether accelerating in this world direction heads toward an obstacle.</summary>
        public bool IsBlockingDirection(Vector3 worldDir)
            => AvoidDanger > 0.3f && Vector3.Dot(worldDir.normalized, -AvoidNormal) > 0.3f;

        // ─── OpenDecider UDP (JSON) ───
        void PollUdp()
        {
            if (udp == null) return;
            string latest = null;
            foreach (var p in udp.Poll()) latest = Encoding.UTF8.GetString(p);   // drop backlog, keep only the latest
            if (latest == null) return;
            var d = MiniJson.ParseObject(latest);
            var v = d.Arr("assist_vec");
            if (v == null || v.Count < 6) return;
            float F(int i) => (float)MiniJson.ToDouble(v[i]);
            var t = new Vector3(F(0), F(1), F(2));
            var r = new Vector3(F(3), -F(4), -F(5));   // Godot convention (yaw · roll + = left) → semantic
            float dur = d.F("duration", -1f);
            if (d.Bool("evade")) TriggerEvade(t, r, dur, "UDP", "EVADE");
            else SetAiAssist(t, r, d.F("authority"), dur, "ASSIST");
            AssistReceived?.Invoke("UDP", TaskLabel);
        }

        // ─── NIL "pilot" set response → maneuver assist (first-order mapping) ───
        public void ApplyNilCommand(NilCommand cmd)
        {
            if (!aiEnabled || cmd.set != "pilot") return;   // the tactical set is handled by ThreatAdvisor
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
                    StartRates(Vector3.zero, new Vector3(0, 0, -mag), 360f / (rates.z * mag), auth, man);   // Godot: left roll
                    break;
                case "evade_left":
                case "evade_right":
                    float sx = man == "evade_left" ? -1f : 1f;
                    // A/D + boost like a pilot: nose unchanged, sideways (boost skipped if the pilot is boosting)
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

        /// <summary>Assists recomputed every tick (level out, target alignment).</summary>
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
                // roll 0, nose level: how far the right wing is raised / how far the nose is raised
                float roll = Mathf.Atan2(transform.right.y, transform.up.y);
                float pitch = Mathf.Asin(Mathf.Clamp(transform.forward.y, -1f, 1f));
                // if the wing is up (left-rolled), roll right (+); if the nose is up, pitch down (-)
                SetAiAssist(Vector3.zero, Clamp1(new Vector3(-pitch * alignGain, 0f, roll * alignGain)), aiAuthority, 0.2f, "level");
            }
            else if (task == "align" && targeting != null && Targetable.Valid(targeting.LockTarget))
            {
                Vector3 aim = targeting.HasLead ? targeting.LeadPoint : targeting.LockTarget.Position;
                SetAssistDirection((aim - transform.position).normalized, aiAuthority, 0.2f, "attack");
            }
        }

        /// <summary>Rotation command turning the nose toward a world direction (semantic: +yaw right, +pitch up).</summary>
        Vector3 AlignRates(Vector3 worldDir)
        {
            if (worldDir.sqrMagnitude < 1e-6f) return Vector3.zero;
            Vector3 d = transform.InverseTransformDirection(worldDir.normalized);   // +Z forward
            float yaw = Mathf.Atan2(d.x, d.z);
            float pitch = Mathf.Atan2(d.y, Mathf.Sqrt(d.x * d.x + d.z * d.z));
            return Clamp1(new Vector3(pitch * alignGain, yaw * alignGain, 0f));
        }

        Vector3 MaxRatesDeg() => fbw != null ? fbw.maxRateDeg * fbw.rateScale : new Vector3(196f, 200f, 237f);

        /// <summary>HUD summary: "AVOID 20m  AI 0.85 EVADE_LEFT" / "AI OFF" / "".</summary>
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
