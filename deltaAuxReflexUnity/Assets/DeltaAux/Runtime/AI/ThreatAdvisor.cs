using System;
using System.Collections.Generic;
using DeltaAux.Combat;
using DeltaAux.Flight;
using UnityEngine;

namespace DeltaAux.AI
{
    /// <summary>Evasion decision record (session log ai_decision).</summary>
    public sealed class ThreatDecision
    {
        public string text;
        public float evadeProb, urgency, rttMs, ttc, threshold;
        public bool evade, pilotShift;
        public string basis;
        public Vector3 dir;
        /// <summary>Missile under evaluation (session log — aggregates outcomes of missiles that triggered AI evasion).</summary>
        public MissileBase missile;
    }

    /// <summary>Emergency evasion execution record (session log ai_break). One per stage for multi-stage maneuvers.</summary>
    public sealed class BreakInfo
    {
        public bool executed;
        public string reason = "", armedBy = "", basis = "";
        /// <summary>ttc = time to closest approach at execution (s), plannedTtc = at planning time.</summary>
        public float dist, ttc, plannedTtc;
        /// <summary>Evasion plan ("C", "B+C", "A(terrain)+B", "C+B", "single") and stage (0 = notch start, 1~3 = maneuvers).</summary>
        public string plan = "";
        public int stage;
        public Vector3 dir;
    }

    /// <summary>Evasion means: A notching · terrain masking, B chaff/flares, C multi-stage maneuver.</summary>
    [Flags]
    public enum EvasionMeans { None = 0, Notch = 1, Countermeasure = 2, Jink = 4 }

    public enum EvasionStyle
    {
        /// <summary>Staged evasion per layer (L1 C, L2 B+C, L3 A+B or C+B).</summary>
        Layered,
        /// <summary>Legacy method (a single emergency break right before impact) — for comparison · verification.</summary>
        SingleBreak,
    }

    /// <summary>
    /// Tactical AI auto-evasion (started from Godot fbw/threat_advisor.gd).
    ///   When there are threats, every queryInterval it asks the NIL "tactical" set about the most dangerous missile (shortest time to impact)
    ///   in an English situation sentence (words + numbers), and arms that missile if evade_now.prob ≥ threshold (with an L4 unresponsive pilot it arms without NIL).
    ///   An armed missile keeps its state until it ends (an evasion once started isn't redone), and every physics step
    ///   evasion proceeds per layer by time to closest approach (CPA, relative velocity based) (see RunLayered).
    ///   — Measured (16 SAM cases): a single lateral break right before impact gets hit by a command-guided 15g SAM almost every time (the proximity fuze detonates at closest approach).
    /// Division of labor: "whether to evade now / how urgent" is the model, "which way · when" is geometry.
    /// Pilot first: no intervention while the pilot is boosting (except with an L1 rationale — ShipFlight.PilotBlocksAiBoost).
    /// L3: pulls the threshold · break timing earlier by the EEG readiness. L4: arms without NIL if the pilot is unresponsive.
    /// The sentence mentions EEG evidence only when present (normal sentences unchanged → keeps the measured 0.55 threshold).
    ///
    /// FBW mode × layer (with an FbwModeController):
    ///   · asking NIL (OpenDecider) and arming happens only on L3 (LLM + NIL), or on L1 · L2 during PANIC auto-evasion (FbwModeController.EvasionPermitted)
    ///     — L1 normally = no AI, L2 normally = LLM only. Barebone has no PANIC at all, so never
    ///   · Cruise: boosts only up · down · left · right (no fore/aft, no pre-emptive push — flies like an airplane and dodges at the moment)
    ///   · other modes: 6 directions as before
    ///   · the break moment is reported as a critical threat → critical-only (aiCriticalOnly) profiles evade too
    ///   · down excluded near the ground (GroundProbe), directions blocked by GCAS excluded
    ///
    /// Ground air defense (from the ThreatManager threat list — only what sensors picked up):
    ///   · MANPADS: the moment IRST (integrated in RWR) catches the launch plume, arms without waiting for NIL + flares immediately (reflex reaction),
    ///     plan = repeated flares + multi-stage hard turns (L1 = hard turns only). It's IR, so no notching · terrain descent. The NIL sentence also states MANPADS · IRST detection.
    ///   · AAA (SPAAG, aaaJinkEnabled — off by default): inside the line of fire (radar fire = RWR "AAA", optical fire = near-miss rounds seen), every aaaJinkInterval
    ///     short boosts alternating left/right perpendicular to the line of fire (Jink) — changes position during the round flight time so the first-order lead misses. No chaff · flares.
    /// </summary>
    [DefaultExecutionOrder(-44)]
    public sealed class ThreatAdvisor : MonoBehaviour
    {
        public bool advise = true;
        [Tooltip("Query interval when there are threats (s)")]
        public float queryInterval = 0.35f;
        [Range(0f, 1f)] public float evadeThreshold = 0.55f;
        public float maxEvadeTime = 2f;
        [Tooltip("Below this altitude (m), downward evasion is excluded (when there is terrain — currently none)")]
        public float lowAltitude = 70f;
        [Tooltip("Only missiles within this distance are evaluated · evaded (generous, so there's time to notch)")]
        public float maxRange = 8000f;

        [Header("Evasion")]
        public EvasionStyle style = EvasionStyle.Layered;
        [Tooltip("SingleBreak method: one emergency break once time to impact drops to or below this (s)")]
        public float breakTtc = 0.2f;
        [Tooltip("SingleBreak method: emergency break boost hold time (s)")]
        public float breakHold = 0.5f;

        [Header("C: multi-stage maneuver")]
        [Tooltip("The 1st maneuver comes this much (s) before the reversal point — so the missile follows to one side")]
        public float jinkLead = 0.5f;
        [Tooltip("Reversal point range (s to closest approach) — actual value is 2×boost speed ÷ missile available lateral accel")]
        public float jinkReversalMin = 0.3f, jinkReversalMax = 1.2f;
        [Tooltip("Last (perpendicular) maneuver timing = reversal point × this value")]
        [Range(0.1f, 0.9f)] public float finalJinkFraction = 0.4f;
        public float finalJinkHold = 0.45f;

        [Header("A: notching · terrain masking (L3)")]
        [Tooltip("Notch only if at least this much time (s) to impact remains (regardless of time if terrain cover exists)")]
        public float notchMinTti = 2.5f;
        [Tooltip("Max depth it can descend to hide behind terrain (m)")]
        public float coverMaxDescent = 400f;
        public float coverStep = 50f;
        [Tooltip("Descend this much further below the terrain masking altitude (m)")]
        public float coverMargin = 25f;
        [Tooltip("Minimum height above ground (m)")]
        public float minClearance = 60f;
        public float notchSteerGain = 2.5f;

        [Header("Last-moment rescue (based on predicted closest approach)")]
        [Tooltip("If within this time (s) to impact the predicted closest approach is inside the rescue radius (BCI: CALM 40 m / FOCUS 30 m), evade immediately — even while the pilot is flying")]
        public float rescueTti = 1.8f;
        [Tooltip("While the pilot is maneuvering and the predicted closest approach is wider than this (m), AI evasion is held off (respects pilot evasion)")]
        public float respectRadius = 50f;
        [Tooltip("Just-before-hit window: within this time (s) to impact + inside the rescue radius, AI evade boost · chaff win over pilot input")]
        public float criticalTti = 1.5f;
        [Tooltip("Just-before-hit priority hold time (s, 0.5 ~ 1.0)")]
        [Range(0.5f, 1f)] public float criticalPriorityTime = 0.8f;
        [Tooltip("If the pilot pushes left/right (or up/down) this much, that becomes the first evasion direction")]
        [Range(0.1f, 1f)] public float pilotDirMin = 0.3f;

        [Header("B: chaff · flares")]
        [Tooltip("In 6DoF (hover), break away sideways at least this far (m) right after chaff (proximity fuze radius 30 m)")]
        public float chaffEscapeDistance = 36f;
        [Tooltip("Chaff interval while notching (s)")]
        public float cmRepeat = 1.2f;
        public int maxBursts = 4;
        [Range(0f, 1f)] public float preEvadeStrength = 0f;
        public float escapeMainWeight = 1f;
        [Range(0f, 1f)] public float escapeAwayPenalty = 0.6f;
        [Tooltip("Evasion decision validity time (s)")]
        public float armTime = 3f;

        [Header("D: ground air defense (AAA · MANPADS)")]
        [Tooltip("Inside an AAA line of fire the AI evades with lateral jinks. Off by default — the pilot dodges AAA personally (ThreatManager warnings · RWR AAA unchanged)")]
        public bool aaaJinkEnabled = false;
        [Tooltip("Jink interval (s) — shorter than the round flight time (1~2 s)")]
        public float aaaJinkInterval = 0.9f;
        [Tooltip("Random spread of the jink interval (± s) — a steady rhythm lets the gunner read it")]
        public float aaaJinkJitter = 0.25f;
        [Tooltip("Jink boost hold time (s)")]
        public float aaaJinkHold = 0.4f;
        [Tooltip("When IRST catches a MANPADS launch, arm immediately + flares without waiting for NIL")]
        public bool manpadsReflex = true;
        [Tooltip("Flare repeat interval during MANPADS evasion (s)")]
        public float manpadsFlareRepeat = 0.6f;
        [Tooltip("Max flare bursts per MANPADS")]
        public int manpadsMaxFlares = 5;

        public event Action<ThreatDecision> Decision;
        public event Action<BreakInfo> BreakExecuted;
        /// <summary>Ground air defense reflex reaction ("manpads_irst" = MANPADS launch detected → arm + flares, "aaa_jink" = AAA line-of-fire jink) · threat source.</summary>
        public event Action<string, Transform> AirDefenseReaction;
        /// <summary>Diagnostics: AAA jink count · MANPADS reflex arm count.</summary>
        public int AaaJinkCount { get; private set; }
        public int ManpadsReflexCount { get; private set; }

        public ThreatDecision LastDecision { get; private set; }
        /// <summary>Last chosen evasion plan ("C", "B+C", "A(terrain)+B", "C+B" …).</summary>
        public string LastPlan { get; private set; } = "";
        /// <summary>Diagnostics: time to closest approach of the missile currently being evaded (most urgent) (-1 if none), number of armed missiles.</summary>
        public float ActiveTgo { get; private set; } = -1f;
        public int ArmedCount => armed.Count;
        /// <summary>Diagnostics: predicted closest approach of the most urgent missile (m, -1 if none), last decision ("respect" = held off to respect pilot evasion).</summary>
        public float ActiveCpa { get; private set; } = -1f;
        public string RescueState { get; private set; } = "";
        /// <summary>Last-moment rescue radius (BCI state: FOCUS 30 m, otherwise 40 m).</summary>
        public float RescueRadius => bci != null ? bci.RescueRadius : 40f;
        public string DebugState => dbgArmed == null ? "" : $"{dbgArmed.plan} st{dbgArmed.stage} tJ1={dbgJ1:0.00} tRev={dbgRev:0.00}";
        Armed dbgArmed;
        float dbgJ1, dbgRev;

        /// <summary>Height above ground (m). Infinity without terrain — filled by the map side once a new map exists.</summary>
        public Func<float> AltitudeProvider { get; set; }

        sealed class Threat
        {
            public MissileBase missile;
            public float dist, closing, ttc;
            public Vector3 losLocal;
            public int count;
            public string text;
        }

        /// <summary>State of one missile evasion was armed against — kept until the missile ends or passes.</summary>
        sealed class Armed
        {
            public MissileBase missile;
            public float until, urg;
            public string by;
            public EvasionMeans means;
            public string plan = "";
            public bool started, notching, fallback;
            /// <summary>Re-lock: guidance was broken (chaff · masking) and reacquired → multi-stage maneuver fitted to the time left at that moment.</summary>
            public bool wasGuided = true, reacquired;
            public float reacqTgo;
            /// <summary>Multi-stage maneuver schedule fitted to the time left at re-lock (sJ1 ≤ 0 = normal schedule) — kept until that maneuver ends.</summary>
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

        /// <summary>Height above ground (AltitudeProvider, otherwise GroundProbe relative to terrain · water, ∞ outside the terrain).</summary>
        float Altitude => AltitudeProvider != null ? AltitudeProvider() : GroundProbe.AltitudeAgl(transform.position) ?? float.PositiveInfinity;

        bool Gated => modes != null && modes.isActiveAndEnabled;
        /// <summary>The current mode × layer doesn't allow AI evasion at all (L1 · L2 normally, Barebone). Critical-only · PANIC evasion count as allowed.</summary>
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
            if (bci == null) bci = gameObject.AddComponent<BciLayerLink>();   // BCI state × layer integration (even in scenes without it)
            if (link != null) link.CommandReceived += OnResult;
        }

        void FixedUpdate()
        {
            float dt = Time.fixedDeltaTime;
            time += dt;
            if (!advise || bridge == null || !bridge.aiEnabled) return;
            if (LayerForbids)
            {
                armed.Clear();   // lowering the layer cancels armed evasions too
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
            if (pending.Count > 16)   // clean up old requests that never got a response
            {
                uint oldest = uint.MaxValue;
                foreach (var k in pending.Keys) oldest = Math.Min(oldest, k);
                pending.Remove(oldest);
            }
        }

        /// <summary>Among missiles aimed at me, the one with the shortest time to impact.</summary>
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
                if (!RwrSymbols.MissileShown(m, threatMgr)) continue;   // MANPADS: unknown until IRST picks up the plume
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
        /// English situation sentence. The nano model can't distinguish distances from numbers alone, so wording is included too
        /// (words+numbers. nano: far 0.16 … imminent 0.59 / small FP8 "Is the missile about to hit us right now?": far 0.1 · approaching 0.3~0.5 · close 0.7 · imminent 0.85).
        /// </summary>
        string Describe(Threat t)
        {
            Vector3 l = t.losLocal;   // +X right, +Y up, +Z forward
            float ang = Mathf.Atan2(l.x, l.z) * Mathf.Rad2Deg;   // forward 0, right +90 (clockwise)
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
            float thr = layers != null ? layers.EffectiveEvadeThreshold(baseThr) : baseThr;   // + EEG readiness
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
                if (preEvadeStrength > 0.01f && !CruiseEvasion)   // Cruise boosts only. At 0 no override at all (so an empty command doesn't just take authority)
                    bridge.TriggerEvade(translate * preEvadeStrength, Vector3.zero,
                        Mathf.Clamp(threat.ttc + 0.4f, 0.6f, maxEvadeTime), "TACTICAL", "AUTO_EVADE");
                info.dir = translate;
                if (armed.TryGetValue(threat.missile, out var prev))
                {
                    prev.until = Mathf.Max(prev.until, time + armTime);   // an ongoing evasion state stays as-is
                    prev.urg = Mathf.Max(prev.urg, urg);
                }
                else armed[threat.missile] = new Armed { missile = threat.missile, until = time + armTime, urg = urg, by = "nil", wasGuided = Guided(threat.missile) };
            }
            LastDecision = info;
            Decision?.Invoke(info);
        }

        // ─────────────────────────────────────────────
        //  Evasion execution (every physics step)
        // ─────────────────────────────────────────────

        /// <summary>
        /// Missile vs ship geometry. Time to impact = distance ÷ closing speed (the standard time-to-go of proportional navigation).
        /// The straight-line closest approach time (CPA) isn't used — right after launch, while climbing · turning, it reads as "closest approach soon (at several km)"
        /// and the evasion ends far too early (measured). Negative while receding.
        /// </summary>
        struct Geometry
        {
            public float dist, closing, tgo;
            /// <summary>Predicted closest approach (m) — if the current relative position · velocity continue. The current distance if already past.</summary>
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
                if (a.started && g.tgo < -0.3f) { drop.Add(kv.Key); continue; }   // passed
                if (g.tgo < 0f) continue;
                if (active == null || g.tgo < ag.tgo) { active = a; ag = g; }
            }
            foreach (var k in drop) armed.Remove(k);
            ActiveTgo = active != null ? ag.tgo : -1f;
            ActiveCpa = active != null ? ag.cpa : -1f;
            if (active == null) return;

            // respect pilot evasion: in the last-moment window, if the pilot is maneuvering and the predicted closest approach is ample, don't start yet
            if (!active.started && ag.tgo <= rescueTti && ag.cpa > respectRadius && PilotManeuvering())
            {
                RescueState = "respect";
                return;
            }
            // just-before-hit window: briefly, AI evade boost · chaff win over pilot boost · translation stick (like Auto-GCAS)
            if (!active.priorityGranted && ag.tgo <= criticalTti && ag.cpa <= RescueRadius)
            {
                active.priorityGranted = true;
                ship.GrantAiPriority(criticalPriorityTime);
                RescueState = "critical";
            }
            if (bci != null && bci.PanicPriority) ship.GrantAiPriority(0.25f);   // during PANIC promotion: AI evasion first
            if (style == EvasionStyle.SingleBreak) RunSingleBreak(active, ag);
            else RunLayered(active, ag);
        }

        /// <summary>Legacy method (for comparison): one emergency break breakTtc before impact. Once per missile (not twice via re-arm).</summary>
        void RunSingleBreak(Armed a, Geometry g)
        {
            if (a.stage > 0) return;
            float bttc = layers != null ? layers.EffectiveBreakTtc(breakTtc) : breakTtc;   // L3 EEG readiness
            if (g.tgo > bttc) return;
            a.started = true;
            a.stage = 1;
            a.plan = "single";
            var dir = PreferredEscape(g, a);
            Boost(a, g, dir, breakHold, false, bttc);
        }

        /// <summary>
        /// Staged evasion per layer:
        ///   L1  C       — multi-stage maneuver only
        ///   L2  B + C   — multi-stage maneuver + automatic chaff (flares if IR). Doesn't take over the flight path
        ///   L3  A + B   — with nearby terrain cover or time to spare (TTI ≥ notchMinTti), turn perpendicular to the radar LOS (beam)
        ///                 (+ dive behind terrain) and chaff — at the beam, chaff and ship share the same Doppler so the radar transfers to the chaff (measured: only at the beam),
        ///                 and with a ground background it loses track right away via the Doppler notch
        ///       C + B   — too close (no time to turn) or the path can't be turned
        ///       during A + B, if guidance isn't broken when the multi-stage maneuver timing arrives, it continues into C (backup)
        /// L1 · L2 have no evasion normally — the plan above applies only during PANIC auto-evasion (aiCriticalOnly profiles only for critical threats).
        /// </summary>
        void RunLayered(Armed a, Geometry g)
        {
            var m = a.missile;
            if (!a.started) ChooseMeans(a, g);   // re-chosen by situation until the maneuver starts (L3)
            Timing(m, out float tJ1, out float tRev, out float tJ3);
            bool guided = Guided(m);

            // re-lock detection: guidance broke after evasion started and was reacquired → multi-stage maneuver fitted to the time left, right away
            if (a.started && guided && !a.wasGuided && g.tgo > 0f)
            {
                a.reacquired = true;
                a.reacqTgo = g.tgo;
                a.sJ1 = -1f;
                if (a.stage >= 3 || a.stage == 0) a.stage = 0;   // an already finished multi-stage maneuver starts fresh
                a.fallback = true;
                a.means |= EvasionMeans.Jink;
                if (!a.plan.Contains("+R")) a.plan += "+R";
                if ((a.means & EvasionMeans.Countermeasure) != 0) DropCountermeasure(a, 0f);
            }
            a.wasGuided = guided;
            if (a.reacquired && a.stage == 0 && a.sJ1 <= 0f && a.reacqTgo < tJ1)
            {
                // less time left than the normal schedule: 1st now, reversal at half the time left (time for the missile to follow the 1st), last at that proportion.
                // this schedule is fixed until this multi-stage maneuver ends (recomputing per stage would put the reversal right after the 1st)
                a.sJ1 = a.reacqTgo + 0.02f;
                a.sRev = Mathf.Min(tRev, a.reacqTgo * 0.5f);
                a.sJ3 = a.sRev * finalJinkFraction;
            }
            if (a.sJ1 > 0f)
            {
                tJ1 = a.sJ1;
                tRev = a.sRev;
                tJ3 = a.sJ3;
                if (a.stage >= 3) a.sJ1 = -1f;   // finished → the next re-lock is computed fresh
            }
            dbgArmed = a; dbgJ1 = tJ1; dbgRev = tRev;

            if ((a.means & EvasionMeans.Notch) != 0 && !a.fallback)
            {
                if (guided && g.tgo <= tJ1)
                {
                    a.fallback = true;   // notching · masking hasn't worked yet → multi-stage maneuver
                    a.means |= EvasionMeans.Jink;
                    a.plan += "+C";
                }
                else
                {
                    SteerNotch(a, g);
                    if ((a.means & EvasionMeans.Countermeasure) != 0 && time >= a.nextCm && a.cmCount < maxBursts && NotchSettled(a, m))
                    {
                        DropCountermeasure(a, cmRepeat);
                        if (!CruiseEvasion) ChaffEscape(a, g);   // 6DoF (hover): break away sideways from the chaff cloud right away
                    }
                    return;
                }
            }
            if (IsManpads(m) && (a.means & EvasionMeans.Countermeasure) != 0 && time >= a.nextCm && a.cmCount < manpadsMaxFlares)
                DropCountermeasure(a, manpadsFlareRepeat);   // keep flaring during the short flight time (more transfer chances)
            if ((a.means & EvasionMeans.Jink) != 0) RunJinks(a, g, tJ1, tRev, tJ3);
        }

        static bool IsManpads(MissileBase m) => m != null && m.Category == ThreatCategory.MANPADS_IR;

        // ── D: ground air defense ──

        /// <summary>
        /// Among ThreatManager threats, MANPADS (IRST detected) → arm immediately + flares, AAA fire → lateral jinks.
        /// If the layer blocks AI evasion, FixedUpdate has already returned.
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
                    aaa = true;   // firing (TTI = ∞ for a lock only)
                    aaaTh = th;
                }
            }
            if (aaa && aaaJinkEnabled) RunAaaJink(aaaTh);
        }

        /// <summary>AAA line-of-fire lateral jink: short boosts alternating left/right perpendicular to the (horizontal) line of fire. The rhythm is randomized.</summary>
        void RunAaaJink(ThreatInfo th)
        {
            if (time < nextAaaJink) return;
            nextAaaJink = time + aaaJinkInterval + ((float)jinkRng.NextDouble() * 2f - 1f) * aaaJinkJitter;
            Vector3 los = th.WorldDirection;
            Vector3 side = Vector3.Cross(Vector3.up, los);
            if (side.sqrMagnitude < 1e-4f) side = transform.right;   // directly above/below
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
        /// Multi-stage maneuver timing — reversal (2nd) point tRev = relative velocity change (2 × boostSpeed) ÷ missile available lateral accel:
        /// within this time the missile can't fully follow the reversal (when the miss is largest). The 1st comes jinkLead earlier (so the missile follows to one side),
        /// the 3rd (perpendicular) at tRev × finalJinkFraction.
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
                    // armed late: no time to reverse → one big move, straight to the last stage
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
                Vector3 d1 = -a.dir0;   // reversal: opposite of the side the missile was following (relative velocity change ×2)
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
                // last: perpendicular to the previous two directions (no time for the missile to respond)
                Vector3 d2 = ChooseEscape(g.losLocal, CruiseEvasion, Altitude >= lowAltitude,
                    d => d == a.dir0 || d == -a.dir0 || d == a.dir1 || d == -a.dir1 || Blocked(d));
                Boost(a, g, d2, finalJinkHold, true, tJ3);
                a.stage = 3;
            }
        }

        /// <summary>
        /// Breakaway right after chaff (Normal · hover L3): evade boost perpendicular to the radar LOS (beam — keeps the same Doppler as the chaff),
        /// held long enough to get chaffEscapeDistance (30 m) away → after the radar transfers to the chaff, the ship is outside the radius even if the missile heads for the chaff.
        /// </summary>
        void ChaffEscape(Armed a, Geometry g)
        {
            Vector3 radar = RadarOrigin(a.missile);
            Vector3 losH = Vector3.ProjectOnPlane(transform.position - radar, Vector3.up);
            if (losH.sqrMagnitude < 1f) losH = transform.forward;
            Vector3 beam = Vector3.Cross(Vector3.up, losH.normalized);
            Vector3 v = ship.Body.linearVelocity;
            if (v.sqrMagnitude > 4f ? Vector3.Dot(beam, v) < 0f : Vector3.Dot(beam, transform.right) < 0f) beam = -beam;   // the way it was going (right if stationary)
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

        // ── A: notching · terrain masking ──

        void ChooseMeans(Armed a, Geometry g)
        {
            var layer = Gated ? modes.EffectiveLayer : AssistLayer.L2_Coop;   // without an FBW mode, L2, which doesn't take over the path
            if (IsManpads(a.missile))
            {
                // infrared: notching · terrain descent are useless → flares + multi-stage hard turns (L1 hard turns only)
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

        /// <summary>Whether it's actually guiding on me now (seeker · command guidance track. Not when extrapolating from memory · target lost).</summary>
        static bool Guided(MissileBase m)
        {
            if (m is MissileController mc)
                return mc.target != null && (mc.Source == GuidanceSource.Datalink || mc.Source == GuidanceSource.Seeker);
            return m.target != null;
        }

        /// <summary>Tracking radar position: the site radar for command guidance, otherwise the missile seeker.</summary>
        static Vector3 RadarOrigin(MissileBase m) =>
            m is MissileController mc && mc.datalink != null ? mc.datalink.Origin : m.transform.position;

        /// <summary>The ground is behind me as seen by the radar (the condition for the Doppler notch to work — a ground radar looking up sees sky, so it doesn't).</summary>
        bool GroundBackdrop(MissileBase m)
        {
            if (!(m is MissileController mc) || mc.datalink == null || self == null) return false;
            return mc.datalink.Evaluate(self).groundBackdrop;
        }

        /// <summary>
        /// Whether descending within coverMaxDescent puts terrain (World · Default) between the radar and me → depth to descend (including coverMargin).
        /// Never descends below the minimum ground clearance minClearance.
        /// </summary>
        bool FindCover(MissileBase m, out float descent)
        {
            descent = 0f;
            Vector3 radar = RadarOrigin(m);
            Vector3 me = transform.position;
            Vector3 dir = (me - radar).normalized;
            Vector3 start = radar + dir * 30f;   // skip the site's own structure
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

        /// <summary>Turns the path perpendicular to the radar LOS (beam) + to the masking altitude (L3 path override, axes the pilot holds stay with the pilot).</summary>
        void SteerNotch(Armed a, Geometry g)
        {
            if (!Gated) return;
            Vector3 radar = RadarOrigin(a.missile);
            Vector3 losH = Vector3.ProjectOnPlane(transform.position - radar, Vector3.up);
            if (losH.sqrMagnitude < 1f) losH = transform.forward;
            Vector3 beam = Vector3.Cross(Vector3.up, losH.normalized);
            Vector3 v = ship.Body.linearVelocity;
            Vector3 refDir = v.sqrMagnitude > 25f ? v : transform.forward;
            if (Vector3.Dot(beam, refDir) < 0f) beam = -beam;   // the beam closer to the current heading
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
                modes.Cruise.Reset();   // afterwards re-remember at the new altitude (so it doesn't climb back to the old altitude and get exposed again)
            }
            else
            {
                modes.InjectOverride(ship.ToCommandLocal(want), Vector3.zero, 1f, 0.25f, false, "NOTCH");
            }
        }

        /// <summary>Notch (LOS speed ≈ 0) or nearly at the masking altitude — when chaff stays in the same Doppler cell.</summary>
        bool NotchSettled(Armed a, MissileBase m)
        {
            Vector3 radar = RadarOrigin(m);
            Vector3 los = (transform.position - radar).normalized;
            float radial = Mathf.Abs(Vector3.Dot(ship.Body.linearVelocity, los));
            return radial < 60f || (a.coverDescent > 0f && transform.position.y - a.targetY < 40f);
        }

        // ── B: chaff (radar · command guidance) / flares (infrared) ──

        void DropCountermeasure(Armed a, float repeat)
        {
            a.nextCm = time + repeat;
            if (dispenser == null) return;
            bool ir = a.missile is MissileController mc && mc.data != null && mc.data.seeker == SeekerType.InfraRed;
            if (ir ? dispenser.DropFlare() : dispenser.DropChaff()) a.cmCount++;
        }

        /// <summary>The pilot is evading personally (translation input or boost).</summary>
        bool PilotManeuvering()
        {
            var c = ship.Command;
            return c.Translation.magnitude >= pilotDirMin || ship.IsPilotBoostHeld;
        }

        /// <summary>
        /// First evasion direction: if the pilot is pushing left/right (otherwise up/down), that direction (less unnatural feel) — chosen geometrically instead if it's nearly on the missile's LOS axis,
        /// blocked by GCAS, or down near the ground.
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
        /// Last-moment rescue: even while the pilot is flying, if the predicted closest approach within rescueTti to impact is inside the rescue radius,
        /// it's treated as "trying but failing to evade" and armed immediately (runs the current layer's evasion).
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

        /// <summary>L4: with an unresponsive pilot, arms evasion against the most dangerous missile without a NIL decision.</summary>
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
        /// Evasion direction: among the 6 directions the pilot can press, the one most perpendicular to the missile LOS (= hardest for the missile to follow)
        /// with strong thrust. Score = weight × (1 − |direction·LOS|) × (1 − penalty for the receding component). The nose isn't turned.
        /// </summary>
        void Escape(Vector3 losLocal, float urg, out Vector3 translate, out Vector3 dirLocal)
        {
            bool allowDown = Altitude >= lowAltitude;
            Func<Vector3, bool> blocked = null;
            if (Gated) blocked = d => modes.IsBlockingDirection(ship.FromCommandLocal(d));
            Vector3 best = ChooseEscape(losLocal, CruiseEvasion, allowDown, blocked, escapeMainWeight, escapeAwayPenalty);
            float mag = 0.6f + 0.4f * Mathf.Clamp01(urg);
            translate = best * mag;   // local = (sway, heave, surge)
            dirLocal = best;
        }

        static readonly Vector3[] AllDirs = { Vector3.forward, Vector3.back, Vector3.left, Vector3.right, Vector3.up, Vector3.down };
        static readonly Vector3[] CruiseDirs = { Vector3.left, Vector3.right, Vector3.up, Vector3.down };

        /// <summary>
        /// Picks the evasion direction (local). cruise = up · down · left · right only. allowDown = the ground is far enough.
        /// blocked = directions GCAS blocks (excluded if any; if all are blocked, blocking is ignored).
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
                    float w = d == Vector3.forward || d == Vector3.up ? mainWeight : 1f;   // main thruster side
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
