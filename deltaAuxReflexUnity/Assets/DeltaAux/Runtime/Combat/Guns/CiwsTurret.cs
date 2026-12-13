using System.Collections.Generic;
using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>
    /// 근접 방어 기관포 (적 SAM 포대 등에 부착). 사거리 안 · 시야(지형) 확보된 상대 진영 기체를 BallisticWeapon 리드 조준으로 사격.
    /// 포탑은 slewRate로만 돈다 → 빠르게 가로지르면 따라오지 못함. ThreatManager가 CIWS_Fire 위협으로 읽는다.
    /// </summary>
    public sealed class CiwsTurret : MonoBehaviour
    {
        public BallisticWeapon gun;
        public Faction faction = Faction.Enemy;
        public float range = 2500f;
        [Tooltip("포탑 선회 속도 (°/s)")]
        public float slewRateDeg = 100f;
        [Tooltip("겨눔 오차가 이 각도(°) 안이면 사격")]
        public float fireConeDeg = 1.5f;
        [Tooltip("미사일도 요격")]
        public bool engageMissiles = true;
        [Tooltip("최저 고각 (°) — 지면을 쏘지 않게")]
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

        /// <summary>최근 0.5 s 안에 t를 향해 쏨.</summary>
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
                // 미사일은 가까울수록 우선 (거리 절반으로 취급)
                float score = t.IsMissile ? dist * 0.5f : dist;
                if (score < bestD) { bestD = score; best = t; }
            }
            return best;
        }
    }
}
