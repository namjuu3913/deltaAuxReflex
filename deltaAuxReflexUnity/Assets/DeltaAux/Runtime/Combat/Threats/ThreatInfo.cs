using System;
using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>Threat type (RWR symbols · FBW evasion rules).</summary>
    /// <remarks>Only append new values at the end (MissileData assets store it as an integer).</remarks>
    public enum ThreatCategory
    {
        RadarLock, ARH_Missile, IR_Missile, SAM_Heavy, CIWS_Fire,
        /// <summary>Self-propelled AA gun (SPAAG) fire-control radar lock · radar-directed fire — RWR "AAA".</summary>
        AAA_Radar,
        /// <summary>SPAAG optically aimed fire — no RWR warning. Only known from near-miss rounds (tracers · shock waves).</summary>
        AAA_Optical,
        /// <summary>Man-portable infrared SAM (MANPADS) — no warning before launch; the IRST catches the plume while the motor burns → RWR "IR".</summary>
        MANPADS_IR,
    }

    /// <summary>Recommended evasive maneuver.</summary>
    public enum EvasionManeuver
    {
        None,
        /// <summary>Beam: perpendicular to the threat line of sight (Doppler notch — effective against radar guidance).</summary>
        Beam,
        /// <summary>Drag: run away from the threat to exhaust the missile's energy (gliding · long range).</summary>
        Drag,
        /// <summary>Hard break: maximum maneuver perpendicular to the line of sight right before impact.</summary>
        Break,
        /// <summary>Terrain descent: low-altitude clutter · terrain masking (large SAMs · radar).</summary>
        Descend,
        /// <summary>Leave the range (CIWS).</summary>
        Extend,
        /// <summary>Lateral jinking across the line of fire (AA guns): change position left/right every round flight time to break lead prediction.</summary>
        Jink,
    }

    /// <summary>Detection path.</summary>
    [Flags]
    public enum ThreatDetection
    {
        None = 0,
        /// <summary>Radar warning receiver — detects radar emissions (locks · ARH seekers · command-guiding sites).</summary>
        Rwr = 1,
        /// <summary>Missile approach warning (UV/IR) — missiles with burning motors, or missiles very close.</summary>
        Maws = 2,
        /// <summary>Simulation omniscient view (ignore-sensors option).</summary>
        Truth = 4,
        /// <summary>Infrared search · track (IRST, integrated with the RWR) — plumes of missiles with burning motors. Cannot catch infrared aiming before launch.</summary>
        Irst = 8,
        /// <summary>Eyes · cockpit sensors — near-miss rounds (tracers · shock waves). The only way to know about radarless optical fire.</summary>
        Visual = 16,
    }

    /// <summary>
    /// One threat (updated by ThreatManager every physics step). Read by FBW auto-evasion · AI tactical decisions (OpenDecider) · RWR/HUD.
    /// Direction · recommended evasion are in hull-local coordinates (+X right, +Y up, +Z forward).
    /// </summary>
    [Serializable]
    public struct ThreatInfo
    {
        /// <summary>Threat source (missile · radar · CIWS turret).</summary>
        public Transform ThreatSource;
        public ThreatCategory Category;
        /// <summary>Threat direction relative to the ship (local, unit vector).</summary>
        public Vector3 Direction;
        /// <summary>Threat direction in world space (unit vector).</summary>
        public Vector3 WorldDirection;
        public float Distance;
        /// <summary>Closing speed (m/s, + = getting closer).</summary>
        public float ClosingSpeed;
        /// <summary>Time to expected impact (s). +∞ if not closing. For radar locks · CIWS, estimated arrival if fired.</summary>
        public float TimeToImpact;
        /// <summary>Missile motor burning (false = gliding — only energy remains).</summary>
        public bool IsMotorBurning;
        /// <summary>Recommended evasion direction (local, unit vector) — horizontal and perpendicular to the line of sight for beaming, includes a downward component for descent.</summary>
        public Vector3 RecommendedEvasion;
        public EvasionManeuver RecommendedManeuver;
        /// <summary>Terrain descent recommended (low altitude for clutter · terrain masking).</summary>
        public bool RecommendTerrainDescent;
        /// <summary>The missile is tracking me with its own radar (ARH Pitbull) or a site is command-guiding it.</summary>
        public bool IsActiveTerminal;
        public ThreatDetection DetectedBy;
        /// <summary>Threat missile (null for radar · CIWS).</summary>
        public MissileBase Missile;
        /// <summary>Threat radar (null for missiles · CIWS).</summary>
        public RadarSensor Radar;
        /// <summary>First detection time (Time.time).</summary>
        public float FirstSeen;
        /// <summary>Threat level 0..1 (TTI · type · burn state) — the sort key.</summary>
        public float Urgency;

        public bool IsMissile => Missile != null;
        public bool IsRadarGuided => Category == ThreatCategory.ARH_Missile || Category == ThreatCategory.SAM_Heavy || Category == ThreatCategory.RadarLock;
        /// <summary>AA gun fire (radar · optical).</summary>
        public bool IsGunfire => Category == ThreatCategory.AAA_Radar || Category == ThreatCategory.AAA_Optical || Category == ThreatCategory.CIWS_Fire;
        /// <summary>Infrared-guided missile (decoyed by flares).</summary>
        public bool IsInfrared => Category == ThreatCategory.IR_Missile || Category == ThreatCategory.MANPADS_IR;

        public override string ToString() =>
            $"{Category} {(ThreatSource != null ? ThreatSource.name : "?")} d={Distance:0}m vc={ClosingSpeed:0} tti={(float.IsInfinity(TimeToImpact) ? "inf" : TimeToImpact.ToString("0.0"))}s " +
            $"{(IsMotorBurning ? "BURN" : "COAST")} -> {RecommendedManeuver}{(RecommendTerrainDescent ? "+DESC" : "")}";
    }
}
