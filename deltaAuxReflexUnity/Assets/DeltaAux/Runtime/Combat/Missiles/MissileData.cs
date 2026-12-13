using System;
using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>Seeker · guidance type.</summary>
    public enum SeekerType
    {
        /// <summary>Passive infrared (heat seeking) — no radar warning, fooled by flares · throttling back.</summary>
        InfraRed,
        /// <summary>Active radar (ARH) — midcourse via launch platform datalink, own radar at Pitbull range.</summary>
        ActiveRadar,
        /// <summary>Command guided (large SAM) — relies on the ground site radar track to the end. Guidance lost if the site loses it.</summary>
        CommandGuided,
    }

    /// <summary>Missile radar seeker settings (copied to RadarSensor).</summary>
    [Serializable]
    public sealed class SeekerRadarSettings
    {
        public float range = 12000f;
        [Range(1f, 90f)] public float halfAngleDeg = 30f;
        public float notchSpeed = 45f;
        public float clutterAgl = 150f;
        [Range(0.05f, 1f)] public float clutterRangeFactor = 0.35f;
        [Range(0f, 1f)] public float clutterHoldPerSecond = 0.5f;
        [Range(0f, 1f)] public float chaffSeduceChance = 0.55f;
        [Range(0f, 1f)] public float chaffResistance = 0f;

        public void ApplyTo(RadarSensor r)
        {
            r.maxRange = range;
            r.azimuthHalfDeg = r.elevationHalfDeg = halfAngleDeg;
            r.notchSpeed = notchSpeed;
            r.clutterAgl = clutterAgl;
            r.clutterRangeFactor = clutterRangeFactor;
            r.clutterHoldPerSecond = clutterHoldPerSecond;
            r.chaffSeduceChance = chaffSeduceChance;
            r.chaffResistance = chaffResistance;
        }
    }

    /// <summary>
    /// Missile performance data — swapping only this on one MissileController makes IR short range / ARH medium range / large SAM.
    /// Assets: Assets/DeltaAux/Missiles/*.asset (menu DeltaAux → Combat → Build Missile Assets).
    /// Code defaults: CreateIr() / CreateArh() / CreateHeavySam().
    ///
    /// Units: distance m · speed m/s · acceleration m/s² · time s · G = 9.81 m/s².
    /// Flight model: a = thrust + drag (−k·ρ·|v|·v) + guidance accel (≤ available G) + gravity, nose along the velocity.
    ///   available G = maxG × min(1, (v / gReferenceSpeed)²) × ρ  — turning ability drops sharply once coasting slows it (energy depletion evasion).
    ///   while turning, induced drag (inducedDrag × lateral accel²/v) applies, so harder turns slow it faster.
    /// </summary>
    [CreateAssetMenu(menuName = "DeltaAux/Missile Data", fileName = "MissileData")]
    public sealed class MissileData : ScriptableObject
    {
        [Header("Identity")]
        public string displayName = "MSL";
        public SeekerType seeker = SeekerType.InfraRed;
        public ThreatCategory threatCategory = ThreatCategory.IR_Missile;

        [Header("Motor — Boost → Sustain → Coast")]
        [Tooltip("Launch rail exit speed (added to the launch platform's velocity)")]
        public float launchSpeed = 30f;
        public float boostTime = 2.5f;
        [Tooltip("Boost thrust acceleration (m/s²)")]
        public float boostAccel = 250f;
        public float sustainTime = 3f;
        public float sustainAccel = 40f;

        [Header("Aerodynamics")]
        [Tooltip("Drag coefficient k (1/m) — at sea level a = k·v²")]
        public float dragK = 0.00012f;
        [Tooltip("Induced (turning) drag coefficient — a_ind = inducedDrag · a_lat² / v")]
        public float inducedDrag = 0.004f;
        [Tooltip("Air density scale height (m) — ρ = exp(−altitude/value)")]
        public float densityScaleHeight = 8500f;
        public bool gravity = true;

        [Header("Maneuver")]
        [Tooltip("Max turn G (at or above gReferenceSpeed, sea level)")]
        public float maxG = 35f;
        [Tooltip("Full maxG at or above this speed — below it, scales by (v/value)²")]
        public float gReferenceSpeed = 600f;
        [Tooltip("Below this speed (m/s) it is uncontrollable → self-destruct")]
        public float minSpeed = 150f;

        [Header("Guidance — Proportional Navigation")]
        [Tooltip("Navigation constant N (3~5)")]
        public float navConstant = 4f;
        [Tooltip("Target acceleration compensation (APN)")]
        public bool augmented = true;
        [Tooltip("Time after launch before guidance starts (s) — flies straight before that (clearing the launch platform)")]
        public float guidanceDelay = 0.4f;
        [Tooltip("Seeker gimbal limit half angle (°) — tracking lost if the target is outside")]
        [Range(5f, 90f)] public float seekerGimbalDeg = 45f;
        [Tooltip("Interval for trying to reacquire after losing track (s)")]
        public float reacquireInterval = 0.3f;
        [Tooltip("Time it keeps flying to the last estimated position after losing track (s), then flies straight")]
        public float memoryTime = 2.5f;

        [Header("IR seeker")]
        [Tooltip("All-aspect (heat tracking from the front too) — off = only within rearAspectHalfDeg from behind")]
        public bool allAspect = true;
        [Range(10f, 180f)] public float rearAspectHalfDeg = 60f;
        [Tooltip("Range at which heat 1 (fighter at max thrust) can be acquired (m)")]
        public float irLockRange = 8000f;
        [Tooltip("Base flare transfer probability (per flare)")]
        [Range(0f, 1f)] public float flareSeduceChance = 0.65f;
        [Range(0f, 1f)] public float flareResistance = 0.2f;
        [Tooltip("A flare must be within this angle (°) of the track point to be in view together")]
        public float flareGateDeg = 8f;
        [Tooltip("Flare probability × (1 + this × side aspect) — the more the target beams sideways, the more flare and airframe separate in view and it gets fooled. 0 = off")]
        [Range(0f, 2f)] public float flareSideAspectBonus = 0f;
        [Tooltip("Flare probability × (1 − this × rear aspect) — fired from the tail (facing the exhaust) the engine heat dominates and it is hard to fool. 0 = off")]
        [Range(0f, 1f)] public float flareRearAspectPenalty = 0f;
        [Tooltip("Flare probability × (1 + this × (1 − 2·throttle)) — easily fooled at low thrust, hard to fool at max thrust. 0 = off")]
        [Range(0f, 1f)] public float flareThrottleWeight = 0f;

        [Header("Active radar seeker")]
        [Tooltip("Own radar activates at this distance (m) to the target (Pitbull)")]
        public float pitbullDistance = 15000f;
        public SeekerRadarSettings radar = new SeekerRadarSettings();

        [Header("Warhead · Fuze")]
        public float damage = 60f;
        [Tooltip("Proximity fuze radius (m) — detonates at the moment it starts receding after entering (CPA)")]
        public float proximityRadius = 8f;
        [Tooltip("Damage fraction at the radius edge for proximity detonation")]
        [Range(0f, 1f)] public float edgeDamageFraction = 0.4f;
        [Tooltip("Time until the fuze arms (s) — so it doesn't burst near its own ship right after launch")]
        public float fuzeArmTime = 0.6f;
        [Tooltip("Max flight time (s) → self-destruct")]
        public float maxFlightTime = 60f;
        [Tooltip("Self-destruct if the target isn't found for this long (s) (no seeker · datalink track, including memory guidance). 0 = off")]
        public float lostTargetSelfDestruct = 5f;
        [Tooltip("Self-destruct when leaving the map (terrain · water) — only when the scene has terrain")]
        public bool destructOutsideMap = false;

        [Header("Look")]
        public float length = 3f, radius = 0.13f;
        public Color bodyColor = new Color(0.9f, 0.9f, 0.88f);
        public Color explosionColor = new Color(1f, 0.6f, 0.2f, 0.9f);
        public float explosionScale = 9f;
        [Tooltip("Missile prefab (empty = shape · trail built in code)")]
        public GameObject prefab;
        public ExhaustSettings exhaust = new ExhaustSettings();

        /// <summary>Rough max range estimate (m, constant-speed approximation — reference for HUD · AI).</summary>
        public float NominalRange => launchSpeed * maxFlightTime * 0.25f
            + 0.5f * boostAccel * boostTime * boostTime + boostAccel * boostTime * (sustainTime + maxFlightTime * 0.3f);

        // ─────────────────────────────────────────────
        //  The 3 default types (rough values at public-information level, tuned to the game's sense of distance)
        // ─────────────────────────────────────────────

        /// <summary>Short-range infrared (rough AIM-9X class): short boost, high G, all-aspect, vulnerable to flares.</summary>
        public static MissileData CreateIr()
        {
            var d = CreateInstance<MissileData>();
            d.name = d.displayName = "IR-SRM";
            d.seeker = SeekerType.InfraRed;
            d.threatCategory = ThreatCategory.IR_Missile;
            d.launchSpeed = 25f; d.boostTime = 2.2f; d.boostAccel = 300f; d.sustainTime = 1.5f; d.sustainAccel = 60f;
            d.dragK = 0.00016f; d.inducedDrag = 0.0035f;
            d.maxG = 40f; d.gReferenceSpeed = 650f; d.minSpeed = 180f;
            d.navConstant = 4f; d.guidanceDelay = 0.25f; d.seekerGimbalDeg = 60f; d.memoryTime = 1.2f;
            d.allAspect = true; d.irLockRange = 9000f; d.flareSeduceChance = 0.65f; d.flareResistance = 0.25f;
            d.damage = 45f; d.proximityRadius = 6f; d.fuzeArmTime = 0.5f; d.maxFlightTime = 30f;
            d.length = 2.9f; d.radius = 0.065f;
            d.exhaust = ExhaustSettings.Short();
            return d;
        }

        /// <summary>Medium-range active radar (rough AIM-120 class): long boost + sustain, datalink → Pitbull, vulnerable to beaming · terrain · chaff.</summary>
        public static MissileData CreateArh()
        {
            var d = CreateInstance<MissileData>();
            d.name = d.displayName = "ARH-MRM";
            d.seeker = SeekerType.ActiveRadar;
            d.threatCategory = ThreatCategory.ARH_Missile;
            d.launchSpeed = 30f; d.boostTime = 3.5f; d.boostAccel = 230f; d.sustainTime = 5f; d.sustainAccel = 35f;
            d.dragK = 0.00009f; d.inducedDrag = 0.004f;
            d.maxG = 30f; d.gReferenceSpeed = 700f; d.minSpeed = 200f;
            d.navConstant = 3.5f; d.guidanceDelay = 0.5f; d.seekerGimbalDeg = 50f; d.memoryTime = 3f;
            d.pitbullDistance = 15000f;
            d.radar = new SeekerRadarSettings { range = 16000f, halfAngleDeg = 30f, notchSpeed = 45f, chaffSeduceChance = 0.55f };
            d.damage = 60f; d.proximityRadius = 10f; d.fuzeArmTime = 1f; d.maxFlightTime = 80f;
            d.length = 3.7f; d.radius = 0.09f;
            d.exhaust = ExhaustSettings.Medium();
            return d;
        }

        /// <summary>Large surface-to-air (rough S-300 class): big boost · very long range · low G · large proximity fuze, site command guidance.</summary>
        public static MissileData CreateHeavySam()
        {
            var d = CreateInstance<MissileData>();
            d.name = d.displayName = "SAM-H";
            d.seeker = SeekerType.CommandGuided;
            d.threatCategory = ThreatCategory.SAM_Heavy;
            // speeds at 2/3 of the original: thrust ×2/3 · drag coefficient ×3/2 → every speed is exactly 2/3 on the same time axis (range about 2/3 too)
            d.launchSpeed = 26.7f; d.boostTime = 6f; d.boostAccel = 146.7f; d.sustainTime = 8f; d.sustainAccel = 20f;
            d.dragK = 0.00009f; d.inducedDrag = 0.0006f;   // induced drag 1/10 (15 G turn deceleration ≈ 22 m/s², previously 216)
            d.maxG = 15f; d.gReferenceSpeed = 600f; d.minSpeed = 167f;
            d.navConstant = 3f; d.guidanceDelay = 1.2f; d.seekerGimbalDeg = 60f; d.memoryTime = 2f;
            d.damage = 100f; d.proximityRadius = 30f; d.edgeDamageFraction = 0.35f; d.fuzeArmTime = 2f; d.maxFlightTime = 120f;
            d.destructOutsideMap = true;
            d.length = 7f; d.radius = 0.25f;
            d.bodyColor = new Color(0.75f, 0.78f, 0.72f);
            d.explosionScale = 18f;
            d.exhaust = ExhaustSettings.Heavy();
            return d;
        }

        /// <summary>
        /// Man-portable infrared SAM (MANPADS — Igla · Stinger class, speed about 2/3 for the game): very short boost but large initial acceleration reaches top speed instantly,
        /// high G, short range. Thick white smoke. Flare probability depends on aspect · throttle (tail · max thrust → low, side · low thrust → high).
        /// </summary>
        public static MissileData CreateManpads()
        {
            var d = CreateInstance<MissileData>();
            d.name = d.displayName = "MANPADS";
            d.seeker = SeekerType.InfraRed;
            d.threatCategory = ThreatCategory.MANPADS_IR;
            // top speed ≈ 380 m/s (about 2/3 of the real Mach 2 class — tuned to the game's sense of distance like the large SAM). Initial acceleration higher than IR-SRM
            d.launchSpeed = 25f; d.boostTime = 0.9f; d.boostAccel = 320f; d.sustainTime = 1.8f; d.sustainAccel = 45f;
            d.dragK = 0.00022f; d.inducedDrag = 0.0045f;
            d.maxG = 32f; d.gReferenceSpeed = 400f; d.minSpeed = 160f;   // reference speed lowered with the slower speed to keep high G
            d.navConstant = 4f; d.guidanceDelay = 0.2f; d.seekerGimbalDeg = 40f; d.memoryTime = 0.8f;
            d.allAspect = true; d.irLockRange = 6000f;
            d.flareSeduceChance = 0.6f; d.flareResistance = 0.15f; d.flareGateDeg = 9f;
            d.flareSideAspectBonus = 0.8f; d.flareRearAspectPenalty = 0.6f; d.flareThrottleWeight = 0.5f;
            d.damage = 35f; d.proximityRadius = 5f; d.edgeDamageFraction = 0.4f; d.fuzeArmTime = 0.4f; d.maxFlightTime = 14f;
            d.lostTargetSelfDestruct = 3f;
            d.length = 1.6f; d.radius = 0.04f;
            d.bodyColor = new Color(0.45f, 0.5f, 0.4f);
            d.explosionScale = 7f;
            d.exhaust = ExhaustSettings.Manpads();
            return d;
        }

        /// <summary>
        /// Probability of being fooled by one flare. ratio = flare heat / (flare heat + target heat), throttle01 = target throttle,
        /// aspectDeg = angle between the target's tail direction and the target→missile direction (0 = dead astern, 90 = side, 180 = head-on).
        /// </summary>
        public float FlareChance(float ratio, float throttle01, float aspectDeg)
        {
            float a = Mathf.Clamp(aspectDeg, 0f, 180f) * Mathf.Deg2Rad;
            float side = Mathf.Sin(a), rear = Mathf.Max(Mathf.Cos(a), 0f);
            float mult = (1f + flareSideAspectBonus * side) * (1f - flareRearAspectPenalty * rear)
                       * (1f + flareThrottleWeight * (1f - 2f * Mathf.Clamp01(throttle01)));
            return Mathf.Clamp01(flareSeduceChance * (1f - flareResistance) * Mathf.Clamp01(ratio * 1.25f) * Mathf.Max(mult, 0f));
        }
    }

    /// <summary>Smoke trail · plume effect values.</summary>
    [Serializable]
    public sealed class ExhaustSettings
    {
        [Header("Smoke (world space particles)")]
        [Tooltip("Boost: smoke particles per meter")]
        public float boostSmokePerMeter = 0.12f;
        public float sustainSmokePerMeter = 0.04f;
        public float boostSmokeSize = 2.2f, sustainSmokeSize = 1.1f;
        [Tooltip("How much the smoke grows over its lifetime")]
        public float smokeGrowth = 5f;
        [Tooltip("Smoke linger time (s)")]
        public float smokeLifetime = 14f;
        public Color boostSmokeColor = new Color(0.86f, 0.86f, 0.84f, 0.55f);
        public Color sustainSmokeColor = new Color(0.9f, 0.9f, 0.9f, 0.28f);
        [Tooltip("Particle cap (per missile)")]
        public int maxParticles = 400;
        [Tooltip("Minimum on-screen size of smoke particles (viewport fraction) — long-range visibility")]
        public float minScreenSize = 0.0025f;

        [Header("Trail (ribbon)")]
        public float trailWidth = 0.9f;
        public float trailTime = 12f;
        [Tooltip("Distance correction: trail width ≥ distance × this (rad) — visible as a line even at 20 km")]
        public float trailMinAngularWidth = 0.0006f;
        public Color trailColor = new Color(0.95f, 0.95f, 0.95f, 0.35f);

        [Header("Plume (nozzle flame)")]
        public Color plumeColor = new Color(1f, 0.72f, 0.35f, 1f);
        public float boostPlumeSize = 2.4f, sustainPlumeSize = 1.2f;
        [Tooltip("Minimum angular size of the plume (rad) — a dot of light even from far away")]
        public float plumeMinAngularSize = 0.0015f;
        public bool pointLight = true;
        public float lightRange = 60f, lightIntensity = 6f;

        [Header("Detach")]
        [Tooltip("How long smoke · trail remain after detonation (s)")]
        public float lingerTime = 16f;

        public static ExhaustSettings Short() => new ExhaustSettings
        {
            boostSmokePerMeter = 0.1f, sustainSmokePerMeter = 0.035f, boostSmokeSize = 1.6f, sustainSmokeSize = 0.8f,
            smokeLifetime = 10f, trailWidth = 0.6f, trailTime = 9f, boostPlumeSize = 1.8f, sustainPlumeSize = 0.9f,
            maxParticles = 300, lingerTime = 12f,
        };

        public static ExhaustSettings Medium() => new ExhaustSettings();

        /// <summary>MANPADS: short but thick white smoke (launch point stands out).</summary>
        public static ExhaustSettings Manpads() => new ExhaustSettings
        {
            boostSmokePerMeter = 0.3f, sustainSmokePerMeter = 0.14f, boostSmokeSize = 2.6f, sustainSmokeSize = 1.7f,
            smokeGrowth = 6f, smokeLifetime = 16f, trailWidth = 1.5f, trailTime = 14f,
            boostSmokeColor = new Color(0.97f, 0.97f, 0.96f, 0.85f), sustainSmokeColor = new Color(0.96f, 0.96f, 0.95f, 0.6f),
            trailColor = new Color(1f, 1f, 1f, 0.6f), boostPlumeSize = 1.6f, sustainPlumeSize = 0.8f,
            maxParticles = 500, lingerTime = 16f,
        };

        public static ExhaustSettings Heavy() => new ExhaustSettings
        {
            boostSmokePerMeter = 0.15f, sustainSmokePerMeter = 0.06f, boostSmokeSize = 4.5f, sustainSmokeSize = 2.2f,
            smokeGrowth = 6f, smokeLifetime = 20f, trailWidth = 2f, trailTime = 18f,
            boostSmokeColor = new Color(0.82f, 0.8f, 0.76f, 0.7f), boostPlumeSize = 5f, sustainPlumeSize = 2.4f,
            maxParticles = 600, lightRange = 120f, lightIntensity = 10f, lingerTime = 20f,
        };
    }
}
