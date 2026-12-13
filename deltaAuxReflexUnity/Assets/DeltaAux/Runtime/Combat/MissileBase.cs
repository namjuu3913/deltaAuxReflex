using System;
using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>Propulsion phase (MissileController). Simple homing missiles (HomingMissile) are always Sustain.</summary>
    public enum MotorPhase { Boost, Sustain, Coast }

    /// <summary>
    /// Common missile base (legacy HomingMissile · new MissileController). Targetable · HUD · RWR · AI evasion · session log ·
    /// round interception (BulletSystem) · ThreatManager only see this shape → adding missile types needs no changes there.
    /// </summary>
    public abstract class MissileBase : MonoBehaviour, IShootDown
    {
        public Faction faction = Faction.Player;
        [Tooltip("Target being chased (null once diverted to a countermeasure — 'evasion succeeded' from the pilot's view)")]
        public Targetable target;

        public abstract float Speed { get; }
        public abstract Vector3 Velocity { get; }
        public bool Done { get; protected set; }
        /// <summary>Distance flown so far (m).</summary>
        public float Traveled { get; protected set; }
        /// <summary>Self-destructs after flying this distance (0 = time based).</summary>
        public float MaxDistance { get; protected set; }

        /// <summary>Motor burning (boost · sustain). false = gliding — only energy remains (FBW evasion timing).</summary>
        public virtual bool IsMotorBurning => !Done;
        public virtual MotorPhase Phase => MotorPhase.Sustain;
        /// <summary>RWR/threat category.</summary>
        public virtual ThreatCategory Category => ThreatCategory.ARH_Missile;
        /// <summary>The missile's own radar is on and illuminating the target (ARH Pitbull) — picked up by the RWR immediately.</summary>
        public virtual bool IsSeekerRadiating => false;
        /// <summary>Current acceleration capability used to estimate time to target (m/s², 0 = unknown).</summary>
        public virtual float AvailableAccel => 0f;

        /// <summary>Detonation (the thing hit, or null).</summary>
        public event Action<MissileBase, Component> Detonated;
        /// <summary>Lost the target (out of view · notch · terrain · countermeasure) = evaded.</summary>
        public event Action<MissileBase> TargetLost;
        public event Action<MissileBase> ShotDown;

        protected void RaiseDetonated(Component hit) => Detonated?.Invoke(this, hit);
        protected void RaiseTargetLost() => TargetLost?.Invoke(this);
        protected void RaiseShotDown() => ShotDown?.Invoke(this);

        /// <summary>Intercepted (by rounds · missiles).</summary>
        public abstract void ShootDown();
    }
}
