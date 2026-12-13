using System;
using UnityEngine;

namespace DeltaAux.Flight
{
    /// <summary>
    /// Flight modes (top → bottom = high assist · safe → manual · high risk). Max speed is ShipFlight.speedLimitMax (300) for all, + panicSpeedBonus (60) in PANIC.
    ///   Cruise   fighter-like (11g, throttle slider)
    ///   Normal   hover — only roll locked at 0° (roll axis → yaw), pitch (±65°) · yaw by stick · mouse, translation in 3D along the nose
    ///   Extreme  free 6DoF (inverted · aerobatic rotation) + attitude stabilization · 6DoF damping
    ///   Barebone mechanical attitude stabilization only, no gravity compensation, BCI · LLM · NIL all off (no PANIC), max speed always + 60 (360)
    /// Normal · Extreme · Barebone automatically go into Ground Skim near the ground (AGL ≤ entry altitude) (see FbwModeController).
    /// </summary>
    public enum FlightMode { Cruise, Normal, Extreme, Barebone }

    /// <summary>
    /// AI layers (all ineffective in Barebone).
    ///   L3 LLM + NIL — LLM target priority + NIL (OpenDecider) tactical evasion · AI coop assist · override
    ///   L2 LLM       — LLM target priority only. In PANIC only OpenDecider auto-evasion turns on
    ///   L1 None      — no AI (pure manual). In PANIC only OpenDecider auto-evasion turns on
    /// (Names kept as-is for saved scene · binding compatibility.)
    /// </summary>
    public enum AssistLayer { L1_Minimal, L2_Coop, L3_ActiveAI }

    public static class AssistLayerExt
    {
        /// <summary>UI display name (L3 LLM+NIL · L2 LLM · L1 NONE).</summary>
        public static string Label(this AssistLayer l) => l switch
        {
            AssistLayer.L3_ActiveAI => "L3 LLM+NIL",
            AssistLayer.L2_Coop => "L2 LLM",
            _ => "L1 NONE",
        };

        /// <summary>Layers that use the LLM (target priority) (L2 · L3).</summary>
        public static bool UsesLlm(this AssistLayer l) => l != AssistLayer.L1_Minimal;

        /// <summary>Layer that uses NIL (tactical evasion · coop assist) even normally (L3).</summary>
        public static bool UsesNil(this AssistLayer l) => l == AssistLayer.L3_ActiveAI;
    }

    /// <summary>
    /// Assist module weights for one mode × layer combination. All are floats, so they're blended as a whole on mode · layer changes
    /// (on/off too, smoothly 0 ↔ 1 — prevents VR motion sickness).
    /// Multiplier fields (Scale) multiply the FlyByWire Inspector values (1 = current value as-is).
    /// </summary>
    [Serializable]
    public struct FbwProfile
    {
        [Header("Core")]
        [Tooltip("Gravity compensation 0..1 (1 = hover, 0 = full Physics.gravity)")]
        [Range(0f, 1f)] public float antiGravity;
        [Tooltip("Linear damping multiplier (FlyByWire.linDrag × this). 0 = keeps speed when you let go")]
        [Range(0f, 3f)] public float linearDamping;
        [Tooltip("Lateral · vertical drift cancellation multiplier (FlyByWire.sasLinGain × this)")]
        [Range(0f, 4f)] public float lateralDamping;
        [Tooltip("Rotation assist 0..1 — 1 = FBW rotation rate control + stops on release, 0 = the stick is torque directly (Newtonian rotation, keeps spinning after release)")]
        [Range(0f, 1f)] public float rotationalDamping;
        [Tooltip("Attitude hold return strength multiplier (FlyByWire.attitudeKp × this). Above 1 = fine attitude stabilization")]
        [Range(0f, 3f)] public float attitudeHold;
        [Tooltip("Spin prevention 0..1 — only meaningful with rotation assist off (minimum rotation damping)")]
        [Range(0f, 1f)] public float antiSpin;

        [Header("Normal")]
        [Tooltip("Horizon lock 0..1 — 1 = roll 0° (pitch ±65° · yaw by stick), translation relative to the nose (heading + pitch) (Normal = 1)")]
        [Range(0f, 1f)] public float worldUp;

        [Header("Cruise")]
        [Tooltip("Fighter-style input 0..1 — ignores left stick sideways · vertical translation, fore/aft is throttle (Cruise = 1)")]
        [Range(0f, 1f)] public float fighterInput;
        [Tooltip("Maneuver limit 0..1 — 1 limits turn acceleration to shared.cruiseMaxG (rotation rate cap = limit g / speed, velocity vector bending to the same g)")]
        [Range(0f, 1f)] public float gLimit;
        [Tooltip("Aero alignment (1/s) — how fast the velocity vector turns toward the nose. 0 = off")]
        [Range(0f, 6f)] public float aeroAlignment;
        [Tooltip("Auto level (wings level when there is no roll input)")]
        [Range(0f, 1f)] public float autoLevel;
        [Tooltip("Altitude hold (remembers altitude when there is no vertical input)")]
        [Range(0f, 1f)] public float altitudeHold;
        [Tooltip("Cruise speed hold (remembers speed when there is no forward input)")]
        [Range(0f, 1f)] public float cruiseSpeedHold;
        [Tooltip("Terrain following (TFR) — altitude hold relative to height above ground + looks at terrain ahead")]
        [Range(0f, 1f)] public float terrainFollow;

        [Header("Safety")]
        [Tooltip("Auto-GCAS collision prevention 0..1")]
        [Range(0f, 1f)] public float gcas;
        [Tooltip("GCAS also turns the nose to avoid (needed when velocity follows the nose, as in cruise)")]
        [Range(0f, 1f)] public float gcasRotate;
        [Tooltip("Top speed limit (decelerates above the pilot-set top speed)")]
        [Range(0f, 1f)] public float speedGovernor;

        [Header("Pilot")]
        [Tooltip("Pilot input amplification (small inputs become large, 1 = as-is)")]
        [Range(1f, 2f)] public float inputGain;
        [Tooltip("Max rotation rate multiplier (FBW authority)")]
        [Range(0.5f, 1.5f)] public float rateAuthority;

        [Header("AI")]
        [Tooltip("How much AI coop assist is allowed (NIL maneuvers · alignment etc., pilot-first blending)")]
        [Range(0f, 1f)] public float aiAssist;
        [Tooltip("How much AI override is allowed (threat evasion · thrust/attitude override · AI boost)")]
        [Range(0f, 1f)] public float aiOverride;
        [Tooltip("At 1, AI override only with a critical threat flag (direct hit · imminent collision)")]
        [Range(0f, 1f)] public float aiCriticalOnly;
        [Tooltip("Allows AI threat evasion (NIL decisions · emergency evade boost · multi-stage maneuvers) — normally L3 only. On L1 · L2 the controller enables it only in PANIC. aiCriticalOnly applies")]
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

        /// <summary>All assists off (full gravity, no damping · alignment · GCAS · AI, stick = torque).</summary>
        public static FbwProfile Off => new FbwProfile { inputGain = 1f, rateAuthority = 1f };

        /// <summary>Same values as the existing flight (when using only FlyByWire without the mode system).</summary>
        public static FbwProfile Legacy => new FbwProfile
        {
            antiGravity = 1f, linearDamping = 1f, lateralDamping = 1f, rotationalDamping = 1f, attitudeHold = 1f,
            speedGovernor = 1f, inputGain = 1f, rateAuthority = 1f, aiAssist = 1f, aiOverride = 1f, aiEvasion = 1f,
        };
    }

    /// <summary>The 3 layer tiers of one flight mode.</summary>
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

    /// <summary>Mode × layer table (Barebone has the same profile regardless of layer — all three slots equal).</summary>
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
            _ => barebone.L1,   // Barebone has no layers (AI off)
        };

        /// <summary>Cruise table version. Bump it when defaults change; MigrateCruise turns saved old values into the new defaults.</summary>
        public const int CruiseSpecVersion = 8;

        /// <summary>
        /// Turns saved old Cruise values (v1: level · altitude hold kicking in immediately, AI coop assist, no maneuver limit) into F-16 style defaults.
        /// true if changed.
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
                // v3: allow AI threat evasion on L2 (coop) too — only evasion-related values, others untouched
                table.cruise.L2.aiOverride = 1f;
                table.normal.L2.aiOverride = 1f;
                table.extreme.L2.aiOverride = 1f;
                table.extreme.L2.aiCriticalOnly = 1f;
            }
            if (version < 4 && table != null)
            {
                // v4: per-layer SAM evasion — AI threat evasion allowed on all layers (L1 = multi-stage maneuver only), Extreme only for critical threats
                foreach (var ml in new[] { table.cruise, table.normal, table.extreme })
                {
                    ml.L1.aiEvasion = ml.L2.aiEvasion = ml.L3.aiEvasion = 1f;
                }
                table.extreme.L1.aiCriticalOnly = 1f;
            }
            if (version < 5 && shared != null)
                shared.evasionBoostSpeed = 60f;   // v5: AI evade boost 40 → 60 m/s (SAM measurements: at 40 the multi-stage maneuver's max miss is ~22 m < 30 m proximity fuze)
            if (version < 6 && table != null)
            {
                // v6: Normal = horizon-locked fast hover, Barebone uses layers too
                table.normal.L1.worldUp = table.normal.L2.worldUp = table.normal.L3.worldUp = 1f;
                table.barebone = DefaultBarebone();
            }
            if (version < 7 && table != null)
                table.extreme = DefaultExtreme();   // v7: Extreme = attitude stabilization + 6DoF damping (fully Newtonian is Barebone L1)
            if (version < 8 && table != null)
            {
                // v8: AI layers redefined (L3 LLM+NIL / L2 LLM / L1 none — L1 · L2 evasion enabled by the controller only in PANIC),
                //     Normal = look-to-move (ship held level), Barebone = a single layerless mechanical stabilization
                foreach (var ml in new[] { table.cruise, table.normal, table.extreme })
                    ApplyAiLayers(ml);
                table.barebone = DefaultBarebone();
            }
            version = CruiseSpecVersion;
            return true;
        }

        // ── Defaults ──
        // AI weights (aiAssist · aiOverride · aiEvasion · aiCriticalOnly) are set by the layer (ApplyAiLayers):
        //   L1 · L2 = 0 (no AI normally — in PANIC the controller enables evasion only), L3 = evasion · override (+ coop assist on Normal · Extreme)
        // The rest (damping · attitude · GCAS · cruise assist) is FBW mechanical assistance, so the mode sets it regardless of layer.

        /// <summary>Rewrites only the AI weights per layer meaning (L1 · L2 = 0, L3 = evasion + override + coop assist — Cruise excludes coop assist).</summary>
        static void ApplyAiLayers(FbwModeLayers ml)
        {
            ml.L1.aiAssist = ml.L1.aiOverride = ml.L1.aiEvasion = ml.L1.aiCriticalOnly = 0f;
            ml.L2.aiAssist = ml.L2.aiOverride = ml.L2.aiEvasion = ml.L2.aiCriticalOnly = 0f;
            ml.L3.aiOverride = ml.L3.aiEvasion = 1f;
            ml.L3.aiCriticalOnly = 0f;
            ml.L3.aiAssist = ml.L3.fighterInput < 0.5f ? 1f : 0f;   // Cruise turns coop assist off (mixed into airplane control it won't go where you want)
        }

        // Cruise  F-16 style: stick = rotation command (11g limit), release holds that attitude · flight path — the assist doesn't intervene while the pilot maneuvers
        //   L1 aero alignment + gravity compensation + strong damping / L2 + level · altitude · speed hold (only when released nearly level) / L3 + TFR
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

        // Normal  hover: roll locked at 0°, pitch · yaw by stick · mouse, translation = along the nose
        //   L1 gravity compensation + damping + GCAS / L2 + input amplification · fine attitude stabilization / L3 L2 + AI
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

        // Extreme free 6DoF (inverted · aerobatic rotation — no attitude limits) + attitude stabilization · 6DoF damping
        //   releasing the stick stops rotation immediately and holds that attitude (including inverted · banked), also catches translation inertia
        //   L1 attitude stabilization + damping + gravity compensation + GCAS / L2 + input amplification · stronger attitude stabilization / L3 L2 + AI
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

        // Barebone pure mechanical attitude stabilization (rotation stop · attitude hold + base damping) only. No gravity compensation · GCAS · AI, layer-independent (all three slots equal)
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

    /// <summary>Module tuning shared regardless of mode.</summary>
    [Serializable]
    public sealed class FbwSharedSettings
    {
        [Header("Blending (prevents VR motion sickness)")]
        [Tooltip("When mode · layer change, all weights blend smoothly over this time (s) (smoothstep)")]
        [Range(0.1f, 1.5f)] public float blendTime = 0.4f;

        [Header("Auto-GCAS")]
        [Tooltip("Detection distance = speed × this time (s)")]
        [Range(0.3f, 4f)] public float gcasLookahead = 1.5f;
        [Tooltip("Minimum detection distance (m)")]
        public float gcasMinDistance = 15f;
        [Tooltip("Detection sphere radius (m, ship size)")]
        public float gcasProbeRadius = 2.6f;
        [Tooltip("Distance to keep from obstacles (m)")]
        public float gcasStandoff = 15f;
        [Tooltip("Below this speed (m/s), probes in the direction the pilot pushes instead of the velocity")]
        public float gcasMinSpeed = 3f;
        [Tooltip("Max forced evade acceleration (m/s²)")]
        public float gcasMaxAccel = 60f;
        [Tooltip("Strength of removing obstacle-ward velocity (1/s)")]
        public float gcasBrakeGain = 4f;
        [Tooltip("Critical threat if time to impact is below this (s) (basis for Extreme L3 AI intervention)")]
        public float gcasCriticalTtc = 1f;

        [Header("Cruise maneuver limit")]
        [Tooltip("Cruise maneuver limit (g) — turn acceleration cap")]
        public float cruiseMaxG = 11f;

        [Header("Cruise assist")]
        [Tooltip("Minimum speed at which aero alignment works (m/s)")]
        public float aeroMinSpeed = 8f;
        [Tooltip("Level hold: bank (rad) → roll command")]
        public float autoLevelGain = 1.5f;
        [Tooltip("Level hold only when bank is within this angle (°) — deliberate banked turns are left alone")]
        public float autoLevelMaxBankDeg = 10f;
        [Tooltip("Altitude hold only when bank is within this angle (°) and")]
        public float altHoldMaxBankDeg = 10f;
        [Tooltip("the flight path angle is within this angle (°) — releasing during a climb · descent keeps that path")]
        public float altHoldMaxPathDeg = 5f;
        [Tooltip("Altitude error (m) → target climb rate (1/s)")]
        public float altitudeGain = 0.6f;
        [Tooltip("Max climb · descent rate (m/s)")]
        public float maxClimbRate = 25f;
        [Tooltip("Climb rate error → vertical acceleration (1/s)")]
        public float climbRateGain = 2f;
        [Tooltip("Flight path angle error (rad) → pitch command")]
        public float pitchGain = 2.5f;
        [Tooltip("Max flight path angle (°)")]
        public float maxFlightPathDeg = 30f;
        [Tooltip("Speed error → acceleration (1/s)")]
        public float speedHoldGain = 1.2f;
        [Tooltip("Max accel/decel of throttle speed control (m/s², excluding drag compensation) — so slamming the throttle doesn't accelerate abruptly")]
        public float cruiseMaxAccel = 40f;
        [Tooltip("Level · altitude · speed hold starts only this long (s) after input is released")]
        public float holdCaptureDelay = 1f;
        [Tooltip("Input below this counts as 'released'")]
        [Range(0f, 0.3f)] public float pilotDeadzone = 0.05f;

        [Header("Terrain following (TFR)")]
        [Tooltip("Minimum height above ground (m)")]
        public float tfrMinClearance = 40f;
        [Tooltip("Releasing above this uses barometric altitude hold instead of TFR (m)")]
        public float tfrMaxClearance = 400f;
        [Tooltip("Look-ahead times for terrain ahead (s)")]
        public float[] tfrLookaheadTimes = { 0.5f, 1f, 2f, 3f };

        [Header("Anti-spin (Extreme L2)")]
        [Tooltip("Strongly damps angular velocity above this (rad/s)")]
        public float antiSpinRate = 3f;
        [Tooltip("Damping of the excess (1/s)")]
        public float antiSpinGain = 6f;
        [Tooltip("Minimum damping of the total angular velocity (1/s)")]
        public float antiSpinBase = 0.3f;

        [Header("Threat (Extreme L3)")]
        [Tooltip("Critical threat if a missile aimed at me arrives within this time (s)")]
        public float missileCriticalTtc = 1.5f;

        [Header("AI evasion")]
        [Tooltip("AI evade boost speed (m/s) — multi-stage maneuvers · emergency evasion · chaff breakaway. Separate from the pilot boost (ShipFlight.boostSpeed)")]
        public float evasionBoostSpeed = 60f;
    }
}
