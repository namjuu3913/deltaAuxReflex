using System;
using DeltaAux.Flight;
using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>
    /// Ship hull integrity · collision damage · respawn (the hull part of Godot player.gd).
    ///   One enemy missile = 25 → destroyed by 4. Collisions: 2.5 per m/s once the impact velocity change exceeds 12 m/s.
    ///   When destroyed, restores instantly at the start position (simple prototype respawn) — removes incoming enemy missiles.
    /// </summary>
    [RequireComponent(typeof(ShipFlight))]
    public sealed class PlayerHull : MonoBehaviour, IDamageable
    {
        public float maxHull = 100f;
        [Tooltip("Attach Floating Origin to this ship — shifts the world when more than 2 km from the origin to prevent VR cockpit UI jitter (float precision)")]
        public bool attachFloatingOrigin = true;
        [Tooltip("Impact velocity change at which collision damage starts (m/s)")]
        public float impactDamageThreshold = 12f;
        [Tooltip("Damage per m/s above the threshold")]
        public float impactDamagePerMps = 2.5f;
        [Tooltip("Damage cap per collision — so high-speed collisions are not instant death (0 = no cap)")]
        public float maxImpactDamage = 40f;
        [Tooltip("Consecutive collisions within this time (s) (wall scraping · bouncing) count as one, with the cap applied to the total")]
        public float impactRepeatWindow = 0.5f;

        public float Hull { get; private set; }
        /// <summary>What was hit last ("name [layer]") — updated right before Impacted.</summary>
        public string LastImpactWith { get; private set; } = "";
        public Faction Faction => Faction.Player;
        public bool IsAlive => Hull > 0f;

        /// <summary>Damage (amount, source).</summary>
        public event Action<float, string> Damaged;
        /// <summary>Collision (velocity change m/s, whether it caused damage) — reported even for light contact.</summary>
        public event Action<float, bool> Impacted;
        /// <summary>Right after hull destruction → respawn.</summary>
        public event Action Respawned;

        ShipFlight ship;
        Pose spawn;
        float impactWindowStart = float.NegativeInfinity, impactWindowDamage;

        void Awake()
        {
            ship = GetComponent<ShipFlight>();
            Hull = maxHull;
            // the player ship is the Floating Origin reference (shifts the world when far from the origin — prevents VR cockpit UI jitter)
            if (attachFloatingOrigin && FloatingOrigin.AutoAttach && GetComponent<FloatingOrigin>() == null) gameObject.AddComponent<FloatingOrigin>();
        }

        void OnEnable() => FloatingOrigin.Shifted += OnOriginShift;
        void OnDisable() => FloatingOrigin.Shifted -= OnOriginShift;
        void OnOriginShift(Vector3 delta) => spawn.position += delta;   // respawn point

        void Start()
        {
            spawn = new Pose(transform.position, transform.rotation);
        }

        public void TakeDamage(float amount, string source)
        {
            if (Hull <= 0f) return;
            Hull = Mathf.Max(Hull - amount, 0f);
            Damaged?.Invoke(amount, source);
            CombatLog.Post($"<color=#ff4433>HIT  -{amount:0}  HULL {Hull / maxHull * 100f:0}%</color>  ({source})");
            if (Hull <= 0f) Breach();
        }

        void OnCollisionEnter(Collision c)
        {
            if (ship.Body == null) return;
            float dv = c.impulse.magnitude / ship.Body.mass;
            bool damaging = dv > impactDamageThreshold;
            LastImpactWith = $"{(c.collider != null ? c.collider.name : "?")} [{LayerMask.LayerToName(c.gameObject.layer)}]";
            Impacted?.Invoke(dv, damaging);
            if (!damaging) return;
            float raw = (dv - impactDamageThreshold) * impactDamagePerMps;
            float dmg = raw;
            if (maxImpactDamage > 0f)
            {
                if (Time.time - impactWindowStart > impactRepeatWindow)
                {
                    impactWindowStart = Time.time;
                    impactWindowDamage = 0f;
                }
                dmg = Mathf.Min(raw, maxImpactDamage - impactWindowDamage);
                impactWindowDamage += Mathf.Max(dmg, 0f);
            }
            if (dmg <= 0f) return;
            CombatLog.Post($"<color=#ff8844>COLLISION  {dv:0} m/s</color>  {LastImpactWith}");   // what was hit
            TakeDamage(dmg, "impact");
        }

        void Breach()
        {
            CombatLog.Post("<color=#ff2222><b>HULL BREACH — SYSTEM RESET</b></color>");
            // remove incoming enemy missiles (prevents repeated hits right after respawn)
            var all = Targetable.All;
            for (int i = all.Count - 1; i >= 0; i--)
                if (all[i].IsMissile && all[i].faction == Faction.Enemy) Destroy(all[i].gameObject);

            ship.Body.position = spawn.position;
            ship.Body.rotation = spawn.rotation;
            transform.SetPositionAndRotation(spawn.position, spawn.rotation);
            ship.ResetFlight();
            Hull = maxHull;
            Respawned?.Invoke();
        }

        /// <summary>Sets the start position to the current position (moves the spawn point).</summary>
        public void SetSpawnHere() => spawn = new Pose(transform.position, transform.rotation);
    }
}
