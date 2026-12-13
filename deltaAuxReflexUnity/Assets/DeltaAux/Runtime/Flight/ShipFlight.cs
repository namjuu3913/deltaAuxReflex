using System;
using DeltaAux.Input;
using UnityEngine;

namespace DeltaAux.Flight
{
    /// <summary>
    /// Ship flight (the flight · top speed · boost · Bio multiplier parts of Godot player.gd).
    ///
    /// Order within one physics tick (same as Godot): input → (Layer 2 assist) → top speed limit → FBW (Layer 1) → boost → over-top-speed deceleration
    /// With FBW off, the old way (direct torque·force + Rigidbody damping).
    /// With an FbwModeController, flight mode × assist layer stages are inserted (input shaping → cruise assist · AI injection · GCAS → damping multipliers → gravity · aero alignment · evade thrust).
    ///
    /// Ship coordinates are Unity local: +X right, +Y up, +Z nose. PilotCommand's translation vector (sway, heave, surge) maps directly to local directions.
    /// </summary>
    [RequireComponent(typeof(Rigidbody))]
    [DefaultExecutionOrder(-50)]
    public sealed class ShipFlight : MonoBehaviour
    {
        public PilotInput input;
        public FlyByWire fbw;
        [Tooltip("Flight mode × assist layer (none = old flight behavior as-is)")]
        public FbwModeController modes;

        [Header("Flight")]
        [Tooltip("Base thrust of the auxiliary thrusters (sideways · reverse · down) (N)")]
        public float baseThrust = 50f;
        [Tooltip("Main thrusters (forward · up) = baseThrust × this multiplier")]
        [Range(1f, 2.5f)] public float mainThrustRatio = 1.8f;
        [Tooltip("Max torque per axis with FBW off (pitch, yaw, roll)")]
        public Vector3 torqueStrength = new Vector3(28f, 35f, 9f);
        [Range(0.1f, 3f)] public float torqueScale = 1f;

        [Header("Speed Limit")]
        [Tooltip("Top speed setting range (m/s). Wheel/hat = ±step, HOTAS throttle = absolute value within the range. Starts at the minimum")]
        public float speedLimitMin = 30f;
        [Tooltip("Base max speed (m/s) — shared by Cruise · Normal · Extreme · Barebone")]
        public float speedLimitMax = 300f;
        public float speedLimitStep = 10f;
        [Tooltip("PANIC speed bonus (m/s) — in PANIC, max speed · set speed + this value (300 → 360). " +
                 "Barebone has no PANIC, but this bonus always applies instead")]
        [Min(0f)] public float panicSpeedBonus = 60f;
        [Tooltip("Deceleration when over top speed (m/s²)")]
        public float speedBrakeDecel = 60f;

        [Header("Boost")]
        [Tooltip("On activation, instantly accelerates to the speed in that direction + this value (m/s, Bio multiplier applied)")]
        public float boostSpeed = 40f;
        [Tooltip("Max boost time while the boost button is held once (s)")]
        public float boostMaxHold = 2f;
        [Tooltip("In PANIC (with rationale), AI evade boost wins even while the pilot holds boost")]
        public bool panicAiEvadeOverridesShift = true;

        [Header("Physics")]
        [Tooltip("Physics rate (Hz). 60, same as the Godot version. 0 = keep the project setting")]
        public int physicsRate = 60;
        [Tooltip("Cap on the rotation speed change a single collision (physics step) can cause (rad/s, 0 = unlimited). " +
                 "Prevents the low-inertia ship from spinning past 10 rad/s when scraping ground · walls, which the FBW took nearly a second to catch — some impact feel remains")]
        [Min(0f)] public float collisionSpinLimit = 1.2f;

        [Header("Bio-FSM (mock F1~F3, BCI later)")]
        [SerializeField] BioState bioState = BioState.Calm;

        /// <summary>When true, translation · boost input is ignored (while typing in the NIL command box, etc.).</summary>
        [NonSerialized] public bool controlsSuspended;

        /// <summary>When true, the real BCI signal is ignored (the tuning panel's VAD simulation is in use).</summary>
        [NonSerialized] public bool manualBioOverride;

        /// <summary>Latest VAD (x Valence, y Arousal, z Dominance, 0..1). Updated by the BCI receiver or the tuning panel.</summary>
        [NonSerialized] public Vector3 bioVad = new Vector3(0.5f, 0.2f, 0.5f);

        /// <summary>Input is taken from here instead of PilotInput (tests · replay · autopilot). null = PilotInput.</summary>
        public Func<PilotCommand> CommandProvider { get; set; }

        /// <summary>While this returns true, no over-top-speed deceleration (when weapons control speed directly, e.g. close-in charges).</summary>
        public Func<bool> SpeedLimitSuspended { get; set; }

        /// <summary>Layer 2 AI assist (none = pilot input as-is).</summary>
        public IFlightAssist Assist { get; set; }

        /// <summary>AI override rationale check (wired by the L1/L2 layers). null = whether the Bio state is PANIC.</summary>
        public Func<bool> PanicOverrideProvider { get; set; }
        public Func<string> OverrideBasisProvider { get; set; }

        public event Action<BioState, BioState> BioStateChanged;   // (new, old)
        public event Action<Vector3> BoostStarted;                 // local direction
        public event Action BoostEnded;
        public event Action<string> AiOverrodePilot;               // rationale

        public Rigidbody Body { get; private set; }
        /// <summary>Bio state in effect — in Barebone the BCI is off, so always Calm (no PANIC).</summary>
        public BioState Bio => BciSuspended ? BioState.Calm : bioState;
        /// <summary>The raw Bio state fed by BCI · mockup (unchanged in Barebone too).</summary>
        public BioState RawBio => bioState;
        /// <summary>Barebone: BCI off (Bio = Calm, no PANIC).</summary>
        public bool BciSuspended => Modes != null && !Modes.BciEnabled;
        public float SpeedLimit { get; private set; }
        public float CurrentThrust => baseThrust * Bio.ThrustMultiplier();
        /// <summary>The PANIC speed bonus is active (PANIC, or always in Barebone).</summary>
        public bool SpeedBonusActive => Bio == BioState.Panic || (Modes != null && Modes.Mode == FlightMode.Barebone);
        /// <summary>Current bonus (m/s): panicSpeedBonus if SpeedBonusActive, otherwise 0.</summary>
        public float SpeedBonus => SpeedBonusActive ? panicSpeedBonus : 0f;
        /// <summary>Current max speed = speedLimitMax (300) + bonus (PANIC · Barebone = 360).</summary>
        public float TopSpeed => speedLimitMax + SpeedBonus;
        /// <summary>
        /// Top speed limit = min(pilot setting + bonus, max speed). In Cruise it doesn't go below the throttle target speed (the slider sets the speed).
        /// </summary>
        public float EffectiveSpeedLimit => Mathf.Max(Mathf.Min(SpeedLimit + SpeedBonus, TopSpeed),
                                                      Modes != null ? Modes.CruiseSpeedCeiling : 0f);
        public float Speed => Body.linearVelocity.magnitude;
        public bool IsBoosting => boosting;
        /// <summary>AI evade boost in progress (HUD: SYS AI OVERRIDE - EVADE direction).</summary>
        public bool IsAiBoosting => aiBoostLeft > 0f;
        public Vector3 AiBoostDirection => aiBoostDir;
        public float BoostTimeLeft => Mathf.Max(boostMaxHold - boostHoldUsed, 0f);
        public string FbwStatus => fbw != null ? fbw.Status : "MANUAL";

        /// <summary>The enabled mode controller (null if missing or disabled).</summary>
        FbwModeController Modes => modes != null && modes.isActiveAndEnabled ? modes : null;

        bool boosting;
        float boostHoldUsed;
        Vector3 boostLocalDir;
        float boostTargetAlong;
        float aiBoostLeft;
        bool aiBoostFull;
        float aiBoostSpeed;

        /// <summary>AI evade boost speed (m/s, before Bio multiplier) — from the FBW mode settings, otherwise same as the pilot boost.</summary>
        public float AiEvasionBoostSpeed => Modes != null ? Modes.EvasionBoostSpeed : boostSpeed;

        /// <summary>
        /// Translation · boost command frame (sway, heave, surge) — horizontal heading in Normal (horizon locked), the ship otherwise.
        /// A forward boost doesn't spear into the ground even with the nose pitched down.
        /// </summary>
        public Quaternion CommandFrame => Modes != null && fbw != null && fbw.IsActive ? Modes.CommandFrame : transform.rotation;
        public Vector3 ToCommandLocal(Vector3 world) => Quaternion.Inverse(CommandFrame) * world;
        public Vector3 FromCommandLocal(Vector3 local) => CommandFrame * local;
        Vector3 aiBoostDir;
        float lastSpeedAxis = -1f;

        void Awake()
        {
            Body = GetComponent<Rigidbody>();
            if (input == null) input = GetComponent<PilotInput>();
            if (fbw == null) fbw = GetComponent<FlyByWire>();
            if (modes == null) modes = GetComponent<FbwModeController>();
            Body.useGravity = false;   // FbwModeController applies gravity directly (minus the gravity compensation weight)
            Body.maxAngularVelocity = 50f;   // lifts Unity's default 7 rad/s cap (Godot has no cap)
            if (physicsRate > 0) Time.fixedDeltaTime = 1f / physicsRate;
            SpeedLimit = speedLimitMin;
        }

        /// <summary>
        /// Entering Barebone (called by FbwModeController): forcibly clears PANIC + ends any AI evade boost · priority in progress
        /// (BCI off — so no stale PANIC lingers after leaving. Real EEG re-feeds it on the next packet).
        /// </summary>
        public void ClearPanicForBarebone()
        {
            aiBoostLeft = 0f;
            aiPriorityLeft = 0f;
            if (bioState != BioState.Calm) SetBioState(BioState.Calm);
        }

        // ── One-shot input in Update (FixedUpdate runs 0 or several times per frame) ──
        /// <summary>This frame's flight command (CommandProvider or PilotInput).</summary>
        public PilotCommand Command => ReadCommand();

        PilotCommand ReadCommand() =>
            CommandProvider != null ? CommandProvider() : input != null ? input.Current : default;

        void Update()
        {
            var c = ReadCommand();
            if (c.speedLimitStep != 0) AdjustSpeedLimit(c.speedLimitStep);
            if (c.hasSpeedLimitAxis && Mathf.Abs(c.speedLimitAxis - lastSpeedAxis) > 0.01f)
            {
                // applied only when the throttle moved → the slider doesn't overwrite a wheel-changed value every frame
                lastSpeedAxis = c.speedLimitAxis;
                SpeedLimit = Mathf.Lerp(speedLimitMin, speedLimitMax, c.speedLimitAxis);
            }
            // FBW mode · assist layer (one-shot)
            if (modes != null)
            {
                if (c.fbwModeSelect >= 1 && c.fbwModeSelect <= 4) modes.SetFlightMode((FlightMode)(c.fbwModeSelect - 1));
                else if (c.fbwModeCycle) modes.SetFlightMode((FlightMode)(((int)modes.Mode + 1) % 4));
                if (c.fbwLayerStep != 0)
                    modes.SetAssistLayer((AssistLayer)Mathf.Clamp((int)modes.BaseLayer + c.fbwLayerStep, 0, 2));
            }
            if (c.bioMock != BioMock.None)
                SetBioState(c.bioMock switch
                {
                    BioMock.Focus => BioState.Focus,
                    BioMock.Panic => BioState.Panic,
                    _ => BioState.Calm,
                });
        }

        Vector3 preStepAngular;
        bool preStepValid;

        void FixedUpdate()
        {
            float dt = Time.fixedDeltaTime;
            preStepAngular = Body.angularVelocity;   // rotation before this physics step (reference for the collision spin limit)
            preStepValid = true;
            if (aiPriorityLeft > 0f) aiPriorityLeft = Mathf.Max(aiPriorityLeft - dt, 0f);
            PilotCommand c = ReadCommand();
            HandleFlight(c, dt);
            HandleBoost(c, dt);
            EnforceSpeedLimit(dt);
        }

        // Collision callbacks run right after the physics step — compared to the pre-step rotation, the rotation change caused by collisions is clipped to collisionSpinLimit.
        // (rotation changed by FBW torque in one step is under 0.5 rad/s, so it never hits the 1.2 cap)
        // So continuous scraping on ground · walls (OnCollisionStay every step) doesn't accumulate the cap each step, collisions can't push the rotation speed
        // past max(pre-step speed, cap) — if the pilot was already spinning fast, that speed stays.
        void OnCollisionEnter(Collision c) => LimitCollisionSpin();
        void OnCollisionStay(Collision c) => LimitCollisionSpin();

        void LimitCollisionSpin()
        {
            if (collisionSpinLimit <= 0f || !preStepValid || Body == null || Body.isKinematic) return;
            Vector3 w = Body.angularVelocity;
            Vector3 dw = w - preStepAngular;
            float cap = Mathf.Max(preStepAngular.magnitude, collisionSpinLimit);
            if (dw.sqrMagnitude <= collisionSpinLimit * collisionSpinLimit && w.sqrMagnitude <= cap * cap) return;
            w = preStepAngular + Vector3.ClampMagnitude(dw, collisionSpinLimit);
            Body.angularVelocity = Vector3.ClampMagnitude(w, cap);
        }

        // ─────────────────────────────────────────────
        //  Flight: input → (Layer 2) → (Layer 1 FBW) → force/torque
        // ─────────────────────────────────────────────
        void HandleFlight(in PilotCommand c, float dt)
        {
            Vector3 rot = c.Rotation;
            // during the AI rescue priority window with an AI evade boost, the pilot translation stick is ignored briefly (aiming = rotation stays with the pilot)
            Vector3 trans = controlsSuspended || (AiPriorityActive && aiBoostLeft > 0f) ? Vector3.zero : c.Translation;
            var m = Modes;
            if (m != null) m.Tick(dt);

            if (fbw != null && fbw.IsActive)
            {
                if (m != null) m.ShapePilot(ref trans, ref rot, c, dt);   // input shaping + Cruise: left stick blocked, throttle slider → forward output
                Vector3 pilotT = trans, pilotR = rot;
                if (Assist != null)
                    Assist.Blend(trans, rot, dt, out trans, out rot);
                // automatically raise thrust so the top speed setting is actually reachable (forward terminal velocity = top speed × 1.2, actual cap is LimitSpeed)
                // based on the Inspector linDrag (independent of the mode damping multiplier → thrust feels the same across modes)
                float need = EffectiveSpeedLimit * 1.2f * fbw.linDrag * Body.mass / Mathf.Max(mainThrustRatio, 0.1f);
                fbw.thrustForce = Mathf.Max(CurrentThrust, need);
                fbw.mainThrustRatio = mainThrustRatio;
                if (m != null)
                {
                    m.ShapeCommands(ref trans, ref rot, pilotT, pilotR, dt);
                    m.ConfigureFbw(fbw, rot, dt);
                }
                fbw.SetTargets(m == null || m.SpeedGovernor > 0.5f ? LimitSpeed(trans) : trans, rot);
                fbw.Step(dt);
                if (m != null) m.ApplyForces(dt);
                return;
            }

            // ── Old way (FBW off): direct torque · force + Rigidbody damping ──
            // semantic rotation → Unity local torque: pitch (+nose up) = -X, yaw (+right turn) = +Y, roll (+right roll) = -Z
            Vector3 s = torqueStrength * torqueScale;
            var localTorque = new Vector3(-rot.x * s.x, rot.y * s.y, -rot.z * s.z);
            if (localTorque != Vector3.zero) Body.AddRelativeTorque(localTorque, ForceMode.Force);
            trans = LimitSpeed(trans);
            var localDir = new Vector3(trans.x,
                trans.y * (trans.y > 0f ? mainThrustRatio : 1f),
                trans.z * (trans.z > 0f ? mainThrustRatio : 1f));
            if (localDir != Vector3.zero) Body.AddRelativeForce(localDir * CurrentThrust, ForceMode.Force);
        }

        public void AdjustSpeedLimit(int steps)
        {
            SpeedLimit = Mathf.Clamp(SpeedLimit + steps * speedLimitStep, speedLimitMin, speedLimitMax);
        }

        /// <summary>Decelerates the excess over top speed (only when not boosting).</summary>
        void EnforceSpeedLimit(float dt)
        {
            if (boosting || (SpeedLimitSuspended != null && SpeedLimitSuspended())) return;
            float gov = Modes != null && fbw != null && fbw.IsActive ? Modes.SpeedGovernor : 1f;   // Barebone = 0
            if (gov <= 0.001f) return;
            Vector3 v = Body.linearVelocity;
            float speed = v.magnitude;
            float excess = speed - EffectiveSpeedLimit;
            if (excess > 0.2f)
                Body.AddForce(-v / speed * Mathf.Min(excess, speedBrakeDecel * dt) * Body.mass * gov, ForceMode.Impulse);
        }

        /// <summary>Near top speed (98%~) reduces thrust components that increase speed further, 0 once over. Braking · side thrust unchanged.</summary>
        Vector3 LimitSpeed(Vector3 trans)
        {
            float limit = EffectiveSpeedLimit;
            float speed = Body.linearVelocity.magnitude;
            if (speed < limit * 0.98f || trans == Vector3.zero) return trans;
            Vector3 vCmd = ToCommandLocal(Body.linearVelocity) / Mathf.Max(speed, 0.001f);
            float along = Vector3.Dot(trans, vCmd);
            if (along <= 0f) return trans;
            float keep = Mathf.Clamp01((limit - speed) / (limit * 0.02f));
            return trans - vCmd * along * (1f - keep);
        }

        // ─────────────────────────────────────────────
        //  Overdrive boost (hold type, no cooldown) — rules same as the Godot player.gd _handle_boost comment
        // ─────────────────────────────────────────────
        void HandleBoost(in PilotCommand c, float dt)
        {
            if (controlsSuspended)
            {
                boostHoldUsed = 0f;
                aiBoostLeft = 0f;
                SetBoosting(false);
                return;
            }
            if (!c.boost)
            {
                boostHoldUsed = 0f;
                // only when the pilot isn't pressing boost: AI evade boost
                if (aiBoostLeft > 0f)
                {
                    aiBoostLeft -= dt;
                    RunBoost(aiBoostDir);
                    return;
                }
                SetBoosting(false);
                return;
            }
            // PANIC (with rationale) or the AI rescue priority window just before a hit: an ongoing AI evade boost wins even if the pilot holds boost
            if (aiBoostLeft > 0f && (PanicOverride() || AiPriorityActive))
            {
                aiBoostLeft -= dt;
                RunBoost(aiBoostDir);
                return;
            }
            aiBoostLeft = 0f;   // pilot boost → AI boost cancelled immediately (pilot first)

            Vector3 held = BoostInputDir(c);
            if (held == Vector3.zero || boostHoldUsed >= boostMaxHold)
            {
                SetBoosting(false);
                return;
            }
            boostHoldUsed += dt;
            RunBoost(held);
        }

        /// <summary>
        /// Translation input → boost direction (local, normalized). An analog axis counts as pressed above 0.5.
        /// If there's an auxiliary direction (sideways · reverse · down), only that; the main direction (forward · up) only when there isn't.
        /// </summary>
        static Vector3 BoostInputDir(in PilotCommand c)
        {
            const float t = 0.5f;
            Vector3 dir = Vector3.zero;
            if (Mathf.Abs(c.sway) > t) dir.x = Mathf.Sign(c.sway);
            if (c.surge < -t) dir.z = -1f;
            if (c.heave < -t) dir.y = -1f;
            if (dir == Vector3.zero)
            {
                if (c.surge > t) dir.z = 1f;
                if (c.heave > t) dir.y = 1f;
            }
            return dir == Vector3.zero ? Vector3.zero : dir.normalized;
        }

        /// <summary>
        /// AI (tactical evasion / NIL) requests a boost. Rejected while the pilot holds boost (pilot first),
        /// except in PANIC with a rationale, which is accepted and the rationale recorded. localDir: ship local direction (+Z forward).
        /// </summary>
        /// <param name="fullReversal">
        /// true (multi-stage maneuver): target = boostSpeed even if the velocity in that direction is negative (was going the other way) — reversing direction doubles the relative velocity change.
        /// false: as before, current velocity in that direction + boostSpeed.
        /// </param>
        /// <param name="speed">Boost speed (m/s, before Bio multiplier). At or below 0, the FBW mode's AI evade boost speed (otherwise boostSpeed).</param>
        public bool RequestAiBoost(Vector3 localDir, float duration, bool fullReversal = false, float speed = -1f)
        {
            if (controlsSuspended || PilotBlocksAiBoost() || localDir == Vector3.zero) return false;
            if (Modes != null && fbw != null && fbw.IsActive && !Modes.AllowsAiEvasion) return false;   // the layer blocks AI threat evasion
            aiBoostFull = fullReversal;
            aiBoostSpeed = speed > 0f ? speed : AiEvasionBoostSpeed;
            if (IsPilotBoostHeld)
                AiOverrodePilot?.Invoke(OverrideBasis());
            aiBoostDir = localDir.normalized;
            aiBoostLeft = duration;
            boosting = false;   // re-target the speed for the new direction
            return true;
        }

        public bool IsPilotBoostHeld => ReadCommand().boost && !controlsSuspended;
        public bool PilotBlocksAiBoost() => IsPilotBoostHeld && !PanicOverride() && !AiPriorityActive;

        /// <summary>
        /// AI rescue priority (short, like Auto-GCAS): for duration (s) the AI evade boost · chaff win over the pilot's boost · translation stick.
        /// Called by ThreatAdvisor just before a hit (predicted closest approach within the proximity fuze radius) · on PANIC promotion.
        /// </summary>
        public void GrantAiPriority(float duration) => aiPriorityLeft = Mathf.Max(aiPriorityLeft, duration);
        public bool AiPriorityActive => aiPriorityLeft > 0f;
        float aiPriorityLeft;

        bool PanicOverride()
        {
            if (!panicAiEvadeOverridesShift) return false;
            if (BciSuspended) return false;   // Barebone: no PANIC
            if (PanicOverrideProvider != null) return PanicOverrideProvider();
            return bioState == BioState.Panic;   // no layer: F3 mockup
        }

        public string OverrideBasis()
        {
            if (OverrideBasisProvider != null) return OverrideBasisProvider();
            return bioState == BioState.Panic
                ? $"Bio-FSM PANIC without EEG pipeline ({(manualBioOverride ? "debug simulation" : "F3 mock")})"
                : "no biometric basis";
        }

        void RunBoost(Vector3 dir)
        {
            if (!boosting || dir != boostLocalDir)
            {
                // at activation / direction change: lock the target to the current velocity in that direction + boostSpeed
                float alongNow = Vector3.Dot(Body.linearVelocity, FromCommandLocal(dir));
                float add = (aiBoostLeft > 0f && aiBoostSpeed > 0f ? aiBoostSpeed : boostSpeed) * Bio.ThrustMultiplier();
                boostTargetAlong = aiBoostFull && aiBoostLeft > 0f ? Mathf.Max(alongNow + add, add) : alongNow + add;
            }
            boostLocalDir = dir;
            SetBoosting(true);
            SustainBoostVelocity();
        }

        void SetBoosting(bool on)
        {
            if (on == boosting) return;
            boosting = on;
            if (on) BoostStarted?.Invoke(boostLocalDir);
            else BoostEnded?.Invoke();
        }

        /// <summary>If the velocity in the boost direction is below the target, makes up only the difference with an impulse.</summary>
        void SustainBoostVelocity()
        {
            Vector3 worldDir = FromCommandLocal(boostLocalDir);
            if (fbw != null && fbw.IsActive)
            {
                if (Assist != null && Assist.IsBlockingDirection(worldDir)) return;
                if (Modes != null && Modes.IsBlockingDirection(worldDir)) return;
            }
            float along = Vector3.Dot(Body.linearVelocity, worldDir);
            if (along < boostTargetAlong)
                Body.AddForce(worldDir * (boostTargetAlong - along) * Body.mass, ForceMode.Impulse);
        }

        public void SetBioState(BioState s)
        {
            if (s == bioState) return;
            var old = bioState;
            bioState = s;
            Debug.Log($"[Bio-FSM] {s} — thrust x{Bio.ThrustMultiplier():0.0} = {CurrentThrust:0.0} N, max speed {TopSpeed:0}" +
                      (BciSuspended ? " (Barebone: BCI off — not applied)" : ""));
            BioStateChanged?.Invoke(s, old);
        }

        /// <summary>Respawn · teleport: zero velocity, boost cleared, FBW attitude memory reset.</summary>
        public void ResetFlight()
        {
            Body.linearVelocity = Vector3.zero;
            Body.angularVelocity = Vector3.zero;
            preStepValid = false;   // respawn inside a collision callback → the collision spin limit doesn't revive the old rotation
            aiBoostLeft = 0f;
            boostHoldUsed = 0f;
            SetBoosting(false);
            if (fbw != null) fbw.ResetController();
            if (Modes != null) Modes.ResetState();
        }
    }
}
