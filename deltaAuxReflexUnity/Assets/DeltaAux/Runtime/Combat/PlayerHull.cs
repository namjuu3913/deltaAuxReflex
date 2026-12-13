using System;
using DeltaAux.Flight;
using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>
    /// 기체 선체 내구도 · 충돌 피해 · 리스폰 (Godot player.gd 선체 부분).
    ///   적 미사일 1발 25 → 4발에 파괴. 충돌: 충격 속도 변화가 12 m/s를 넘으면 1 m/s당 2.5.
    ///   파괴되면 시작 위치에서 즉시 복구 (프로토타입용 간이 리스폰) — 날아오던 적 미사일 제거.
    /// </summary>
    [RequireComponent(typeof(ShipFlight))]
    public sealed class PlayerHull : MonoBehaviour, IDamageable
    {
        public float maxHull = 100f;
        [Tooltip("Floating Origin을 이 기체에 붙임 — 원점에서 2 km 넘게 멀어지면 월드를 옮겨 VR 콕핏 UI 떨림(float 정밀도)을 막음")]
        public bool attachFloatingOrigin = true;
        [Tooltip("충돌 피해가 시작되는 충격 속도 변화량 (m/s)")]
        public float impactDamageThreshold = 12f;
        [Tooltip("임계값을 넘는 1 m/s당 피해")]
        public float impactDamagePerMps = 2.5f;
        [Tooltip("충돌 한 번 피해 상한 — 고속 충돌로 즉사하지 않게 (0 = 상한 없음)")]
        public float maxImpactDamage = 40f;
        [Tooltip("이 시간(s) 안의 연속 충돌(벽 긁기 · 튕김)은 한 번으로 보고 합쳐서 상한 적용")]
        public float impactRepeatWindow = 0.5f;

        public float Hull { get; private set; }
        /// <summary>마지막으로 부딪힌 것 ("이름 [레이어]") — Impacted 직전에 갱신.</summary>
        public string LastImpactWith { get; private set; } = "";
        public Faction Faction => Faction.Player;
        public bool IsAlive => Hull > 0f;

        /// <summary>피해 (양, 출처).</summary>
        public event Action<float, string> Damaged;
        /// <summary>충돌 (속도 변화량 m/s, 피해 여부) — 가벼운 접촉도 보고.</summary>
        public event Action<float, bool> Impacted;
        /// <summary>선체 파괴 → 리스폰 직후.</summary>
        public event Action Respawned;

        ShipFlight ship;
        Pose spawn;
        float impactWindowStart = float.NegativeInfinity, impactWindowDamage;

        void Awake()
        {
            ship = GetComponent<ShipFlight>();
            Hull = maxHull;
            // 플레이어 기체가 Floating Origin 기준 (원점에서 멀어지면 월드를 옮김 — VR 콕핏 UI 떨림 방지)
            if (attachFloatingOrigin && FloatingOrigin.AutoAttach && GetComponent<FloatingOrigin>() == null) gameObject.AddComponent<FloatingOrigin>();
        }

        void OnEnable() => FloatingOrigin.Shifted += OnOriginShift;
        void OnDisable() => FloatingOrigin.Shifted -= OnOriginShift;
        void OnOriginShift(Vector3 delta) => spawn.position += delta;   // 리스폰 지점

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
            CombatLog.Post($"<color=#ff8844>COLLISION  {dv:0} m/s</color>  {LastImpactWith}");   // 무엇에 부딪혔는지
            TakeDamage(dmg, "impact");
        }

        void Breach()
        {
            CombatLog.Post("<color=#ff2222><b>HULL BREACH — SYSTEM RESET</b></color>");
            // 날아오던 적 미사일 제거 (리스폰 직후 연속 피격 방지)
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

        /// <summary>시작 위치를 지금 위치로 바꿈 (스폰 지점 이동).</summary>
        public void SetSpawnHere() => spawn = new Pose(transform.position, transform.rotation);
    }
}
