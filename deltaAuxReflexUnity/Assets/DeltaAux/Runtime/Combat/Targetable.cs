using System;
using System.Collections.Generic;
using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>
    /// 표적이 될 수 있는 것 (적 기체 · 적 미사일 · 플레이어). Godot의 "enemy" / "enemy_missile" / "player" 그룹 대신.
    /// 레이더(IRST) · 락온 · AI 우선순위 · HUD가 All 목록을 훑는다.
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

        /// <summary>HUD · 로그 지정명: BOT-123 / LNC-123 / MSL-123.</summary>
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

        /// <summary>파괴 · 기폭 직전에 소유 컴포넌트가 호출.</summary>
        public void NotifyDestroyed() => Destroyed?.Invoke(this);

        /// <summary>충돌체 → 그 충돌체를 가진 표적 (자식 충돌체도 위로 찾아감).</summary>
        public static Targetable Of(Component c) => c != null ? c.GetComponentInParent<Targetable>() : null;

        public static bool Valid(Targetable t) => t != null && t.IsAlive;
    }
}
