using System.Collections.Generic;
using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>
    /// Close-in weapon system (attached to enemy SAM sites etc.). Fires with BallisticWeapon lead aiming at opposing craft within range and line of sight (terrain).
    /// The turret turns only at slewRate → it cannot keep up with fast crossing targets. ThreatManager reads it as a CIWS_Fire threat.
    /// </summary>
    public sealed class CiwsTurret : MonoBehaviour
    {
        public BallisticWeapon gun;
        public Faction faction = Faction.Enemy;
        public float range = 2500f;
        [Tooltip("Turret slew rate (°/s)")]
        public float slewRateDeg = 100f;
        [Tooltip("Fire when the aim error is within this angle (°)")]
        public float fireConeDeg = 1.5f;
        [Tooltip("Also intercept missiles")]
        public bool engageMissiles = true;
        [Tooltip("Minimum elevation (°) — so it does not shoot the ground")]
        public float minElevationDeg = -5f;

        static readonly List<CiwsTurret> active = new List<CiwsTurret>();
        public static IReadOnlyList<CiwsTurret> Active => active;

        public Targetable Target { get; private set; }
        public bool Firing { get; private set; }
        public LeadSolution LastLead { get; private set; }

        Vector3 prevTargetVel, targetAcc;
        float lastFire = -99f;

        void OnEnable() => active.Add(this);
        void OnDisable() => active.Remove(this);

        void Awake()
        {
            if (gun == null) gun = GetComponentInChildren<BallisticWeapon>();
        }

        /// <summary>Fired toward t within the last 0.5 s.</summary>
        public bool IsEngaging(Targetable t) => t != null && Target == t && Time.time - lastFire < 0.5f;

        void FixedUpdate()
        {
            float dt = Time.fixedDeltaTime;
            Firing = false;
            if (gun == null) return;
            var t = Pick();
            if (t != Target) { Target = t; prevTargetVel = t != null ? t.Velocity : Vector3.zero; targetAcc = Vector3.zero; }
            if (Target == null) return;

            targetAcc = Vector3.Lerp(targetAcc, (Target.Velocity - prevTargetVel) / dt, 0.15f);
            prevTargetVel = Target.Velocity;
            var lead = gun.Lead(Target, targetAcc);
            LastLead = lead;
            if (!lead.valid) return;
            Vector3 want = lead.aimDirection;
            Quaternion q = Quaternion.RotateTowards(transform.rotation, Quaternion.LookRotation(want, Vector3.up), slewRateDeg * dt);
            transform.rotation = q;
            if (Vector3.Angle(transform.forward, want) <= fireConeDeg)
            {
                if (gun.Fire(dt) > 0) lastFire = Time.time;
                Firing = true;
            }
        }

        Targetable Pick()
        {
            Targetable best = null;
            float bestD = range;
            Vector3 o = transform.position;
            foreach (var t in Targetable.All)
            {
                if (!t.IsAlive || t.faction == faction) continue;
                if (t.IsMissile && !engageMissiles) continue;
                Vector3 d = t.Position - o;
                float dist = d.magnitude;
                if (dist > bestD) continue;
                float el = Mathf.Asin(Mathf.Clamp(d.y / Mathf.Max(dist, 0.01f), -1f, 1f)) * Mathf.Rad2Deg;
                if (el < minElevationDeg) continue;
                if (Physics.Linecast(o + d / dist * 2f, t.Position, out var hit, MissileController.TerrainMask, QueryTriggerInteraction.Ignore)
                    && hit.collider.GetComponentInParent<Targetable>() != t) continue;
                // missiles get priority the closer they are (treated as half the distance)
                float score = t.IsMissile ? dist * 0.5f : dist;
                if (score < bestD) { bestD = score; best = t; }
            }
            return best;
        }
    }
}
