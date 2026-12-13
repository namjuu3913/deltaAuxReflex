using System;
using System.Collections.Generic;
using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>
    /// Anything that can be targeted (enemy craft · enemy missile · player). Replaces Godot's "enemy" / "enemy_missile" / "player" groups.
    /// Radar (IRST) · lock-on · AI priority · HUD scan the All list.
    /// </summary>
    public sealed class Targetable : MonoBehaviour
    {
        public ContactKind kind = ContactKind.Bot;
        public Faction faction = Faction.Enemy;

        static readonly List<Targetable> all = new List<Targetable>();
        public static IReadOnlyList<Targetable> All => all;

        public event Action<Targetable> Destroyed;

        Rigidbody body;
        IDamageable damageable;
        MissileBase missile;

        /// <summary>HUD · log designation: BOT-123 / LNC-123 / MSL-123.</summary>
        public string Designation
        {
            get
            {
                string p = kind switch { ContactKind.Launcher => "LNC", ContactKind.Missile => "MSL", ContactKind.Player => "PLR", _ => "BOT" };
                return $"{p}-{Mathf.Abs(GetInstanceID()) % 1000:000}";
            }
        }

        public Vector3 Position => transform.position;

        public Vector3 Velocity => missile != null ? missile.Velocity : body != null ? body.linearVelocity : Vector3.zero;

        public bool IsAlive => this != null && isActiveAndEnabled && (damageable == null || damageable.IsAlive)
                               && (missile == null || !missile.Done);

        public bool IsEnemyShip => faction == Faction.Enemy && (kind == ContactKind.Bot || kind == ContactKind.Launcher);
        public bool IsMissile => kind == ContactKind.Missile;
        public MissileBase Missile => missile;

        void Awake()
        {
            body = GetComponent<Rigidbody>();
            damageable = GetComponent<IDamageable>();
            missile = GetComponent<MissileBase>();
        }

        void OnEnable() => all.Add(this);
        void OnDisable() => all.Remove(this);

        /// <summary>Called by the owning component right before destruction · detonation.</summary>
        public void NotifyDestroyed() => Destroyed?.Invoke(this);

        /// <summary>Collider → the target that owns it (searches up from child colliders).</summary>
        public static Targetable Of(Component c) => c != null ? c.GetComponentInParent<Targetable>() : null;

        public static bool Valid(Targetable t) => t != null && t.IsAlive;
    }
}
