using System;
using DeltaAux.Combat;
using DeltaAux.Input;
using UnityEngine;

namespace DeltaAux.Flight
{
    /// <summary>
    /// Modular fly-by-wire — flight mode (FlightMode) × assist layer (AssistLayer) matrix.
    ///
    /// One physics tick (called by ShipFlight.HandleFlight):
    ///   Tick ─ detect mode · layer changes, temporary layer promotion timer, critical threat check, weight blending
    ///   ShapePilot ─ pilot input amplification
    ///   (TacticalAssistBridge.Blend ─ AI coop assist / threat evasion, limited by this controller's aiAssist · aiOverride weights)
    ///   ShapeCommands ─ CruiseAssist → AI override injection → Auto-GCAS command trimming · nose avoidance
    ///   ConfigureFbw ─ FlyByWire damping · attitude hold · rotation assist (Newtonian rotation) multipliers
    ///   (FlyByWire.Step)
    ///   ApplyForces ─ gravity (compensated) → aero alignment → GCAS forced evade thrust → AI evade thrust
    ///
    /// When mode · layer change, all weights are blended with smoothstep over shared.blendTime (default 0.4 s) (prevents VR motion sickness).
    ///
    /// AI layers (AssistLayer): L3 LLM + NIL / L2 LLM / L1 none. On L1 · L2 in PANIC (BciLayerLink calls SetPanicEvasion)
    ///   only OpenDecider (NIL) auto-evasion turns on — coop assist · override stay off.
    /// Barebone: a single layer-independent mechanical stabilization, no gravity compensation, BCI · LLM · NIL · auto-evasion all off
    ///   (entering releases PANIC evasion · temporary layer promotion. The pilot's chosen layer is remembered and reapplied on leaving Barebone).
    /// Ground Skim (Normal · Extreme · Barebone): enters automatically when height above ground (AGL) is at or below skimEnterAltitude, exits at or above skimExitAltitude
    ///   (hysteresis). While active, ship pitch · roll are locked at 0° (only yaw by stick), translation is relative to the horizontal heading, altitude only via up · down input (heave) —
    ///   gaze · pitch can't change it. Gravity is cancelled by ground effect (Barebone included), vertical velocity is damped by ground effect.
    /// Without this component ShipFlight behaves exactly as before (no gravity · FlyByWire values as-is).
    /// </summary>
    [RequireComponent(typeof(ShipFlight))]
    [DefaultExecutionOrder(-55)]
    public sealed class FbwModeController : MonoBehaviour, IFbwAiHook
    {
        [Header("State (changes during play are blended in)")]
        [SerializeField] FlightMode flightMode = FlightMode.Normal;
        [SerializeField] AssistLayer assistLayer = AssistLayer.L3_ActiveAI;

        [Header("Normal (only roll locked at 0° — pitch · yaw by stick · mouse)")]
        [Tooltip("In Normal · Ground Skim, right stick left/right (roll axis) input becomes a left/right turn (yaw) — off = only twist yaws")]
        public bool useRollAxisAsYawInNormal = true;
        [Tooltip("Normal ship pitch limit (±°) — mouse · stick pitch raises and lowers the nose, translation follows the nose (0° locked in Ground Skim)")]
        [Range(10f, 85f)] public float normalPitchLimit = 65f;
        [Tooltip("Level-lock attitude tracking natural frequency (rad/s, critically damped) — larger is stiffer")]
        [Range(2f, 20f)] public float normalAttitudeOmega = 8f;

        [Header("Ground Skim (automatic in Normal · Extreme · Barebone)")]
        [Tooltip("Automatic Ground Skim near the ground")]
        [SerializeField] bool groundSkimEnabled = true;
        [Tooltip("Enter when height above ground (AGL) drops to or below this (m)")]
        [SerializeField, Min(0f)] float skimEnterAltitude = 25f;
        [Tooltip("Exits only above this (m) — higher than the entry altitude (hysteresis, prevents flicker at the boundary)")]
        [SerializeField, Min(0f)] float skimExitAltitude = 40f;
        [Tooltip("Ground effect vertical damping (1/s) — catches vertical velocity without up · down input (holds altitude even in weakly damped modes like Barebone)")]
        [SerializeField, Range(0f, 6f)] float groundEffectDamping = 1.5f;
        [Tooltip("Minimum height (m) at which Auto-GCAS ignores the ground directly below during Ground Skim — the down key can descend to this height. " +
                 "Actual threshold = this + descent speed × skimGcasLead (intervenes earlier when descending fast)")]
        [SerializeField, Min(0f)] float skimGcasFloor = 4f;
        [Tooltip("Descent speed margin added to the Ground Skim GCAS floor height (s)")]
        [SerializeField, Range(0f, 2f)] float skimGcasLead = 0.6f;
        [Tooltip("Ground Skim ignores GCAS only when the detected point is at or below the ground directly below + this height (m) — GCAS still blocks upslopes ahead")]
        [SerializeField, Min(0f)] float skimSlopeMargin = 1.5f;

        [Header("Cruise throttle (joystick base throttle slider)")]
        [Tooltip("Invert slider direction (T.16000M: pushing forward lowers raw → on)")]
        public bool invertThrottleSlider = true;
        [Tooltip("Throttle 0..1 used when there's no slider (keyboard · editor tests)")]
        [Range(0f, 1f)] public float debugCruiseThrottle = 0.3f;
        [Tooltip("Throttle currently applied (read-only). 0..1 × ShipFlight.speedLimitMax = target cruise speed")]
        [Range(0f, 1f)] [SerializeField] float cruiseThrottle;

        [Header("Tuning (asset values take priority when an asset is assigned)")]
        public FbwTuning tuningAsset;
        public FbwModeTable table = new FbwModeTable();
        public FbwSharedSettings shared = new FbwSharedSettings();

        [SerializeField, HideInInspector] int cruiseSpecVersion;   // 0 = old scene values (moved to the new Cruise defaults once in Awake · OnValidate)

        [Header("Live (read-only — blended weights currently applied)")]
        [SerializeField] FbwProfile live = FbwProfile.Legacy;
        [SerializeField] string liveStatus = "";

        /// <summary>Flight mode changed (new mode).</summary>
        public event Action<FlightMode> OnFlightModeChanged;
        /// <summary>The applied layer changed (including temporary promotion · release).</summary>
        public event Action<AssistLayer> OnAssistLayerChanged;
        /// <summary>Auto-GCAS started acting (distance to the obstacle m).</summary>
        public event Action<float> OnGCASActivated;
        public event Action OnGCASDeactivated;
        /// <summary>The critical threat flag newly turned on (rationale).</summary>
        public event Action<string> OnCriticalThreat;
        /// <summary>Ground Skim entered (true) / exited (false).</summary>
        public event Action<bool> OnGroundSkimChanged;
        /// <summary>PANIC auto-evasion (L1 · L2) on (true) / off (false).</summary>
        public event Action<bool> OnPanicEvasionChanged;

        // ── State ──
        public FlightMode Mode => appliedMode;
        /// <summary>The layer the pilot chose (independent of temporary promotion).</summary>
        public AssistLayer BaseLayer => assistLayer;
        /// <summary>The layer currently applied (the promoted value during temporary promotion).</summary>
        public AssistLayer EffectiveLayer => layerOverrideLeft > 0f ? layerOverride : assistLayer;
        public bool IsLayerOverridden => layerOverrideLeft > 0f;
        public float LayerOverrideTimeLeft => layerOverrideLeft;
        /// <summary>The (blended) weights currently applied.</summary>
        public FbwProfile Current => live;
        public bool IsBlending => blendT < Blend;
        /// <summary>Blend progress 0..1 (1 = done).</summary>
        public float BlendProgress => Mathf.Clamp01(blendT / Blend);
        public bool CriticalThreat => criticalLeft > 0f;
        public string CriticalReason { get; private set; } = "";
        public AutoGcas Gcas { get; } = new AutoGcas();
        public CruiseAssist Cruise { get; } = new CruiseAssist();
        /// <summary>Whether GCAS is actually intervening now (danger × weight).</summary>
        public bool GcasActive => Gcas.Danger * live.gcas > 0f;
        /// <summary>FBW is on and this controller handles collision prevention (TacticalAssistBridge uses this instead of its own avoidance).</summary>
        public bool HandlesCollision => isActiveAndEnabled && fbw != null && fbw.IsActive;
        /// <summary>AI coop assist weight 0..1.</summary>
        public float AiAssistWeight => live.aiAssist;
        public bool AllowsAiOverride => AiOverrideWeight(false) >= 0.5f;
        /// <summary>Whether AI threat evasion (emergency evade boost · multi-stage maneuvers) is allowed now (L3, or L1 · L2 in PANIC).</summary>
        public bool AllowsAiEvasion => AiEvasionWeight(false) >= 0.5f;
        /// <summary>Not in a state that never does AI threat evasion (a critical-only weight counts as allowed) — whether ThreatAdvisor asks NIL.</summary>
        public bool EvasionPermitted => live.aiEvasion >= 0.01f || PanicEvasionActive;

        /// <summary>A mode where BCI · LLM · NIL are alive (Barebone = false).</summary>
        public bool AiSystemsEnabled => appliedMode != FlightMode.Barebone;
        /// <summary>Applies BCI (brainwave · Bio-FSM PANIC) (Barebone = false — no PANIC at all).</summary>
        public bool BciEnabled => AiSystemsEnabled;
        /// <summary>The AI layer actually in effect (null in Barebone).</summary>
        public AssistLayer? ActiveAiLayer => AiSystemsEnabled ? EffectiveLayer : (AssistLayer?)null;
        /// <summary>LLM (target priority) allowed — L2 · L3.</summary>
        public bool AllowsLlm => AiSystemsEnabled && EffectiveLayer.UsesLlm();
        /// <summary>NIL (OpenDecider) allowed — L3, or during L1 · L2 PANIC auto-evasion (evasion queries only).</summary>
        public bool AllowsNil => AiSystemsEnabled && (EffectiveLayer.UsesNil() || PanicEvasionActive);
        /// <summary>OpenDecider auto-evasion is on due to PANIC (kept refreshed by BciLayerLink, false in Barebone).</summary>
        public bool PanicEvasionActive => panicEvadeLeft > 0f && AiSystemsEnabled;
        public float PanicEvasionTimeLeft => PanicEvasionActive ? panicEvadeLeft : 0f;

        /// <summary>In Ground Skim (automatic, hysteresis).</summary>
        public bool GroundSkimActive => skimActive;
        /// <summary>Ground Skim blend weight 0..1.</summary>
        public float GroundSkimWeight => skimW;
        /// <summary>Last measured height above ground (m, ∞ if no ground).</summary>
        public float GroundAltitude { get; private set; } = float.PositiveInfinity;
        /// <summary>The current mode uses Ground Skim (Normal · Extreme · Barebone).</summary>
        public bool SkimAllowedInMode => appliedMode != FlightMode.Cruise;
        public float SkimEnterAltitude { get => skimEnterAltitude; set { skimEnterAltitude = Mathf.Max(value, 0f); ClampSkim(); } }
        public float SkimExitAltitude { get => skimExitAltitude; set { skimExitAltitude = Mathf.Max(value, 0f); ClampSkim(); } }
        public bool GroundSkimEnabled { get => groundSkimEnabled; set => groundSkimEnabled = value; }
        /// <summary>Top speed limit weight (Barebone = 0).</summary>
        public float SpeedGovernor => live.speedGovernor;
        /// <summary>How much AI was mixed into the command this tick (the larger of injection and tactical AI).</summary>
        public float AiIntervention { get; private set; }
        public string Source { get; private set; } = "";
        /// <summary>Cruise throttle currently applied 0..1 (the merge value while merging on entry).</summary>
        public float CruiseThrottle => cruiseThrottle;
        /// <summary>Throttle 0..1 indicated by the slider (or debugCruiseThrottle).</summary>
        public float ThrottleInput { get; private set; }
        /// <summary>Whether throttle input comes from a physical slider (false = debugCruiseThrottle).</summary>
        public bool ThrottleFromSlider { get; private set; }
        /// <summary>Target cruise speed set by the throttle (m/s) — throttle 1 = current max speed (+ bonus in PANIC).</summary>
        public float CruiseTargetSpeed => cruiseThrottle * SpeedMax;
        /// <summary>The throttle is handling forward output (Cruise, blend weight > 0).</summary>
        public bool ThrottleActive => live.fighterInput > 0.001f;
        /// <summary>Floor for the ShipFlight top speed limit — so the top speed limit doesn't block the throttle target speed.</summary>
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

        // AI injection
        Vector3 aiT, aiR;
        float aiAuth, aiLeft;
        bool aiCritical;
        Vector3 aiAvoidDir;
        float aiAvoidAccel, aiAvoidLeft;
        bool aiAvoidCritical;

        /// <summary>Maneuver limit acceleration (m/s²): gLimit 1 = cruiseMaxG, blended smoothly from 100 g (effectively none) during blending.</summary>
        float ManeuverAccel => Mathf.Lerp(100f, S.cruiseMaxG, Mathf.Clamp01(live.gLimit)) * 9.81f;

        /// <summary>Turn acceleration of the last physics tick (g, component perpendicular to velocity) — for tuning · tests.</summary>
        public float TurnG { get; private set; }
        Vector3 prevVel;

        FbwModeTable Table => tuningAsset != null ? tuningAsset.table : table;
        FbwSharedSettings S => tuningAsset != null ? tuningAsset.shared : shared;
        /// <summary>The shared settings in use (the tuning asset if any).</summary>
        public FbwSharedSettings Shared => S;
        /// <summary>AI evade boost speed (m/s).</summary>
        public float EvasionBoostSpeed => S.evasionBoostSpeed;
        float Blend => Mathf.Max(currentBlend > 0f ? currentBlend : S.blendTime, 0.01f);

        void OnValidate()
        {
            if (FbwModeTable.MigrateCruise(ref cruiseSpecVersion, table, shared))
                Debug.Log("[FBW] Mode × layer table updated to new defaults (v8: L3 LLM+NIL / L2 LLM / L1 none, Normal look-to-move, single Barebone) — save the scene.");
            ClampSkim();
        }

        /// <summary>Exit altitude is at least 1 m above entry altitude (with 0 hysteresis it flickers at the boundary).</summary>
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
            live = Target();   // start without blending
            ClampSkim();
        }

        void OnDisable()
        {
            if (fbw != null) fbw.Scales = FbwAssistScales.Identity;   // when off, FlyByWire values as-is
        }

        // ─────────────────────────────────────────────
        //  External API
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
        /// Crisis: sets the layer to layer for duration (usually promoting to L3). Afterwards blends back to the original layer.
        /// With releaseBlend > 0 only the return blends over that time (s) (hands control back slowly). Calling repeatedly with the same value keeps it.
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
        /// Restarts the throttle from the current forward speed ratio and merges into the slider value over blendTime
        /// (automatic on Cruise entry · respawn — so output doesn't jump at once even if slider position and speed differ).
        /// </summary>
        public void SyncCruiseThrottle()
        {
            float vFwd = body != null ? Vector3.Dot(body.linearVelocity, transform.forward) : 0f;
            throttleMergeFrom = cruiseThrottle = Mathf.Clamp01(Mathf.Max(vFwd, 0f) / SpeedMax);
            throttleMergeT = 0f;
        }

        /// <summary>Speed at throttle 1 = current max speed (+ bonus in PANIC).</summary>
        float SpeedMax => Mathf.Max(ship != null ? ship.TopSpeed : 0f, 1f);

        public void ClearTemporaryLayerOverride()
        {
            layerOverrideLeft = 0f;
            ApplyStateChanges();
        }

        /// <summary>
        /// PANIC auto-evasion (called continuously by BciLayerLink during PANIC): enables AI threat evasion · NIL evasion queries for hold (s).
        /// For L1 · L2 (L3 has it on already); coop assist · override are not enabled. Ignored in Barebone, returns false.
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
            Debug.Log(on ? $"[FBW] PANIC auto-evasion ON ({EffectiveLayer.Label()})" : "[FBW] PANIC auto-evasion OFF");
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

        /// <summary>AI override weight — with aiCriticalOnly, only for a critical threat (or a critical injection).</summary>
        public float AiOverrideWeight(bool criticalHint)
        {
            float w = live.aiOverride;
            bool critOk = criticalLeft > 0f || criticalHint;
            return w * Mathf.Lerp(1f, critOk ? 1f : 0f, Mathf.Clamp01(live.aiCriticalOnly));
        }

        /// <summary>AI threat evasion weight — with aiCriticalOnly, only for a critical threat (or criticalHint). 1 during PANIC auto-evasion.</summary>
        public float AiEvasionWeight(bool criticalHint)
        {
            if (PanicEvasionActive) return 1f;
            bool critOk = criticalLeft > 0f || criticalHint;
            return live.aiEvasion * Mathf.Lerp(1f, critOk ? 1f : 0f, Mathf.Clamp01(live.aiCriticalOnly));
        }

        /// <summary>Reports the intervention weight the tactical AI (TacticalAssistBridge) used this tick — so rotation commands take effect in Extreme.</summary>
        public void ReportAiAuthority(float w) => bridgeAuthority = Mathf.Max(bridgeAuthority, Mathf.Clamp01(w));

        /// <summary>Respawn · teleport: resets altitude/speed memory · AI injection.</summary>
        public void ResetState()
        {
            levelActive = false;   // recapture from the respawn attitude
            Cruise.Reset();
            Gcas.Clear();
            ClearAiInjection();
            criticalLeft = 0f;
            SyncCruiseThrottle();
            UpdateGroundSkim(0f, true);   // straight to the respawn point's altitude (no blending)
        }

        // ─────────────────────────────────────────────
        //  Pipeline (called by ShipFlight)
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
            FbwProfile target = Target();   // re-read every tick → live Inspector tuning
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
        //  Ground Skim: AGL hysteresis (enter ≤ enter, exit ≥ exit)
        // ─────────────────────────────────────────────
        static readonly RaycastHit[] skimHits = new RaycastHit[4];

        /// <summary>Height above ground (m): the closer of terrain · water (GroundProbe) and a downward raycast (World layer meshes). ∞ if none.</summary>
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

        /// <summary>AGL measurement → enter · exit decision → weight blending (no blending with snap). Exits in Cruise · when disabled.</summary>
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

        /// <summary>Level-lock weight = max(the mode's horizon lock, Ground Skim).</summary>
        float LevelWeight => Mathf.Max(Mathf.Clamp01(live.worldUp), Mathf.SmoothStep(0f, 1f, skimW));

        // ─────────────────────────────────────────────
        //  Roll-locked attitude (Normal · Ground Skim): roll 0°, Normal = yaw + pitch (±limit) by stick · mouse, Ground Skim = pitch 0° too
        // ─────────────────────────────────────────────
        bool levelActive;
        float levelYaw, levelPitch, levelEntryRoll, levelEntryPitch, levelEntryPitchAbs, levelT;

        /// <summary>
        /// Reference frame for translation · boost commands — with roll locked, the nose without roll (Normal: heading + pitch, Ground Skim: horizontal heading), otherwise the ship.
        /// (sway, heave, surge) commands are rotated into world directions by this.
        /// </summary>
        public Quaternion CommandFrame => levelActive && LevelWeight >= 0.5f ? Quaternion.Euler(-levelPitch, levelYaw, 0f) : transform.rotation;
        /// <summary>Target heading · pitch (°, pitch + = up). Ship attitude target = (LevelPitch, LevelYaw, roll 0°).</summary>
        public float LevelYaw => levelYaw;
        public float LevelPitch => levelPitch;
        /// <summary>Translation reference direction (world) — Normal = target nose, Ground Skim = horizontal heading, otherwise the nose.</summary>
        public Vector3 LookDirection => CommandFrame * Vector3.forward;
        /// <summary>Whether roll-locked attitude control is active (Normal · Ground Skim).</summary>
        public bool VirtualLookActive => levelActive && LevelWeight >= 0.5f;
        /// <summary>In Ground Skim: pitch input blocked, ship pitch 0° (altitude only via up · down).</summary>
        public bool PitchLocked => VirtualLookActive && skimActive;
        /// <summary>Whether the Normal ship pitch reached its limit (±normalPitchLimit).</summary>
        public bool PitchAtLimit => VirtualLookActive && !skimActive && Mathf.Abs(levelPitch) >= normalPitchLimit - 0.05f;

        /// <summary>Start from the current attitude: heading · gaze pitch keep the nose, ship pitch · roll go to 0° over blendTime (doesn't flip at once even entering inverted).</summary>
        void StartLevel()
        {
            Vector3 f = transform.forward;
            levelYaw = Mathf.Abs(f.y) < 0.999f ? Mathf.Atan2(f.x, f.z) * Mathf.Rad2Deg : transform.eulerAngles.y;
            levelEntryPitch = Mathf.Asin(Mathf.Clamp(f.y, -1f, 1f)) * Mathf.Rad2Deg;
            levelPitch = skimW >= 0.5f ? 0f : levelEntryPitch;   // Ground Skim is pitch 0°
            levelEntryPitchAbs = Mathf.Abs(levelPitch);
            Quaternion noRoll = Quaternion.Euler(-levelEntryPitch, levelYaw, 0f);
            float roll = (Quaternion.Inverse(noRoll) * transform.rotation).eulerAngles.z;
            levelEntryRoll = roll > 180f ? roll - 360f : roll;
            levelT = 0f;
            levelActive = true;
        }

        /// <summary>
        /// Pilot input shaping: ① input amplification (keeps the ±1 limit)
        /// ② fighter-style input (Cruise, fighterInput weight — smoothly to 0 during blending): blocks all left stick translation X · Y · Z.
        ///    Forward output is throttle slider → cruiseThrottle → CruiseAssist (ShapeCommands). Rotation (right stick) unchanged.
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
            // level lock (Normal · Ground Skim): roll axis input → yaw (roll unused)
            float wu = LevelWeight;
            if (wu > 0.001f && useRollAxisAsYawInNormal)
            {
                rot.y = Mathf.Clamp(rot.y + rot.z * wu, -1f, 1f);
                rot.z *= 1f - wu;
            }
            // Ground Skim: pitch · roll input blocked — altitude only via up · down (heave)
            float sk = Mathf.SmoothStep(0f, 1f, skimW);
            if (sk > 0.001f)
            {
                rot.x *= 1f - sk;
                rot.z *= 1f - sk;
            }
        }

        /// <summary>Slider -1..1 → 0..1 (InverseLerp, inverted), otherwise debugCruiseThrottle. Mixed with smoothstep while merging on entry.</summary>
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

            // cruise assist
            float throttleSpeed = ThrottleActive ? CruiseTargetSpeed : -1f;
            if (live.autoLevel > 0.001f || live.altitudeHold > 0.001f || live.cruiseSpeedHold > 0.001f || live.terrainFollow > 0.001f
                || throttleSpeed >= 0f)
                Cruise.Apply(ref trans, ref rot, pilotT, pilotR, body, transform, live, s, thrustPos, thrustNeg, linDrag, dt,
                             throttleSpeed, live.fighterInput);
            else
                Cruise.Reset();

            // AI override injection (axes the pilot is using stay as-is)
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
                // Ground Skim: changing altitude with the up · down keys is normal → GCAS ignores the ground directly below down to the floor height (+ descent speed margin)
                // (collision protection against side obstacles like walls · slopes and near the floor stays)
                // not ignored if the detected point is higher than the ground directly below (upslope · mound ahead) — slopes under 45° used to count as 'floor'
                // so during fast skimming GCAS turned off for a hill ahead, the ship flew straight into it and tumbled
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

        /// <param name="rot">Final rotation command this tick (pitch, yaw, roll) — used to integrate the Normal target attitude.</param>
        public void ConfigureFbw(FlyByWire f, Vector3 rot, float dt)
        {
            if (f == null) return;
            var s = S;
            // roll lock: yaw = world Y axis, pitch = stick · mouse (0° in Ground Skim), roll target from the entry value → 0°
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
                    levelPitch = Mathf.MoveTowards(levelPitch, 0f, rateP * 0.5f * dt);   // Ground Skim: ship pitch locked at 0° (altitude only via heave)
                else
                {
                    // Normal: mouse · stick pitch = ship pitch (only roll locked at 0°) — if the entry pitch is beyond the limit, narrow to the limit over blendTime
                    float lim = Mathf.Lerp(Mathf.Max(levelEntryPitchAbs, normalPitchLimit), normalPitchLimit, k);
                    levelPitch = Mathf.Clamp(levelPitch + Mathf.Clamp(rot.x, -1f, 1f) * rateP * dt, -lim, lim);
                }
                heading = Quaternion.Euler(-levelPitch, levelYaw, 0f);   // translation reference = nose (yaw + pitch, no roll)
                attTarget = Quaternion.Euler(-levelPitch, levelYaw, levelEntryRoll * (1f - k));
                // feed-forward: yaw = world up axis, pitch = horizontal right axis (Euler(-p): increasing p = nose up = negative rotation about the right axis)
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
                // while the AI intervenes momentarily, rotation commands act as rotation rates (Extreme L3)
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
            // Ground Skim = ground effect: gravity compensation (Barebone included) + vertical velocity damping without up · down input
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

        /// <summary>Whether a boost · charge heads toward an obstacle.</summary>
        public bool IsBlockingDirection(Vector3 worldDir) => live.gcas > 0.5f && Gcas.IsBlocking(worldDir);

        // ─────────────────────────────────────────────
        FbwProfile Target() => Table.Get(appliedMode, EffectiveLayer);

        /// <summary>If the mode · applied layer changed, start blending from the current values to the new target + events (Inspector changes are caught here too).</summary>
        void ApplyStateChanges()
        {
            bool modeChanged = appliedMode != flightMode;
            bool layerChanged = appliedLayer != EffectiveLayer;
            if (!modeChanged && !layerChanged) return;
            // returning to the original layer after a temporary promotion uses the specified return time, otherwise the default blendTime
            bool releasing = layerChanged && !IsLayerOverridden && overrideReleaseBlend > 0f;
            currentBlend = releasing ? overrideReleaseBlend : -1f;
            if (releasing) overrideReleaseBlend = -1f;
            blendFrom = live;
            blendT = 0f;
            if (modeChanged)
            {
                var old = appliedMode;
                appliedMode = flightMode;
                Cruise.Reset();   // remember altitude · speed again in the new mode
                if (appliedMode == FlightMode.Barebone)
                {
                    // Barebone: BCI · AI all off → release PANIC evasion · temporary promotion · AI injection (the pilot's chosen layer is remembered)
                    panicEvadeLeft = 0f;
                    layerOverrideLeft = 0f;
                    criticalLeft = 0f;
                    ClearAiInjection();
                    UpdatePanicEvent();
                    if (ship != null) ship.ClearPanicForBarebone();
                }
                if (appliedMode == FlightMode.Cruise && old != FlightMode.Cruise) SyncCruiseThrottle();   // prevents an output jump at the moment of entry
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

        /// <summary>Critical threat if a missile aimed at me arrives within missileCriticalTtc.</summary>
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
        //  Inspector tests (component ⋮ menu, during play)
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
