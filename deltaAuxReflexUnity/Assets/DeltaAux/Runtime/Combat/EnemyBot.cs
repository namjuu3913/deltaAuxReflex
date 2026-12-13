using DeltaAux.Flight;
using System;
using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>
    /// 적 스웜 봇 (Godot enemy_bot.gd).
    ///   거리 > far   → 플레이어에게 접근
    ///   거리 < near  → 이탈
    ///   그 사이      → 공전 + 사인파 수직 회피 + preferred 거리 스프링
    /// 항상 플레이어를 바라봄. 교전 반경(engageRange)이 있으면 밖에서는 배치 위치에서 대기.
    /// 지형 회피는 새 맵이 생기면 다시 붙인다 (Godot판은 HTerrain 전용이었음).
    /// </summary>
    [RequireComponent(typeof(Rigidbody))]
    public class EnemyBot : MonoBehaviour, IDamageable
    {
        [Header("Distance")]
        public float preferredDistance = 50f;
        public float nearDistance = 40f;
        public float farDistance = 60f;

        [Header("Forces")]
        [Tooltip("접근/이탈 추력 (N). 종단 속도 ≈ 힘 / (질량 × 감쇠 2)")]
        public float approachForce = 40f;
        public float orbitForce = 25f;
        [Tooltip("적정 거리 안에서 preferred로 당기는 스프링 (N/m)")]
        public float distanceSpring = 1.5f;
        public float evadeForce = 50f;
        public float evadeFrequency = 0.5f;

        [Header("Combat")]
        public float maxHealth = 1f;

        [Header("Engagement")]
        [Tooltip("이 거리 안에 플레이어가 들어오면 교전. 0 = 항상 추적")]
        public float engageRange = 0f;
        [Tooltip("교전 해제 거리 = engageRange × 이 값")]
        public float disengageFactor = 1.4f;
        [Tooltip("대기 중 배치 위치로 돌아가는 스프링 (1/s²)")]
        public float homeSpring = 1.5f;

        public event Action<EnemyBot> DestroyedEvent;
        public event Action<EnemyBot, bool> EngagementChanged;

        public Faction Faction => Faction.Enemy;
        public bool IsAlive => health > 0f;
        public float Health => health;
        public bool Engaged { get; private set; } = true;
        public Vector3 HomePosition { get; private set; }

        protected Rigidbody body;
        protected Transform player;
        Rigidbody playerBody;
        float health;
        float orbitSign, evadePhase, time;
        Targetable targetable;

        protected virtual void Awake()
        {
            body = GetComponent<Rigidbody>();
            body.useGravity = false;
            body.freezeRotation = true;          // 회전은 코드가 결정 (Godot lock_rotation)
            if (body.linearDamping <= 0f) body.linearDamping = 2f;
            targetable = GetComponent<Targetable>();
            health = maxHealth;
            orbitSign = UnityEngine.Random.value < 0.5f ? 1f : -1f;
            evadePhase = UnityEngine.Random.value * Mathf.PI * 2f;
        }

        protected virtual void OnEnable() => FloatingOrigin.Shifted += OnOriginShift;
        protected virtual void OnDisable() => FloatingOrigin.Shifted -= OnOriginShift;
        void OnOriginShift(Vector3 delta) => HomePosition += delta;

        protected virtual void Start()
        {
            HomePosition = transform.position;
            Engaged = engageRange <= 0f;
            FindPlayer();
        }

        protected void FindPlayer()
        {
            foreach (var t in Targetable.All)
                if (t.kind == ContactKind.Player)
                {
                    player = t.transform;
                    playerBody = t.GetComponent<Rigidbody>();
                    return;
                }
        }

        /// <summary>체력을 maxHealth로 (값을 코드로 바꾼 뒤).</summary>
        public void ResetHealth() => health = maxHealth;

        public Targetable PlayerTarget => player != null ? player.GetComponent<Targetable>() : null;

        protected virtual void FixedUpdate()
        {
            if (player == null) { FindPlayer(); if (player == null) return; }
            float dt = Time.fixedDeltaTime;
            time += dt;

            Vector3 toPlayer = player.position - body.position;
            float dist = toPlayer.magnitude;
            if (dist < 0.01f) return;
            Vector3 dir = toPlayer / dist;
            Vector3 up = SafeUp(dir);

            if (engageRange > 0f)
            {
                bool was = Engaged;
                if (Engaged && dist > engageRange * disengageFactor) Engaged = false;
                else if (!Engaged && dist < engageRange) Engaged = true;
                if (Engaged != was) EngagementChanged?.Invoke(this, Engaged);
                if (!Engaged)
                {
                    Vector3 toHome = HomePosition - body.position;
                    Vector3 hold = Vector3.ClampMagnitude(toHome * homeSpring - body.linearVelocity, approachForce / body.mass) * body.mass;
                    body.AddForce(hold, ForceMode.Force);
                    Face(dir, up);
                    return;
                }
            }

            body.AddForce(Steering(dir, dist, up), ForceMode.Force);
            Face(dir, up);
        }

        Vector3 Steering(Vector3 dir, float dist, Vector3 up)
        {
            if (dist > farDistance) return dir * approachForce;
            if (dist < nearDistance) return -dir * approachForce;
            // 공전 접선 (플레이어 방향 × 위) + 거리 스프링 + 사인파 수직 회피
            Vector3 tangent = Vector3.Cross(dir, up).normalized * orbitSign;
            Vector3 f = tangent * orbitForce;
            f += dir * (dist - preferredDistance) * distanceSpring;
            Vector3 vertical = (up - dir * Vector3.Dot(dir, up)).normalized;
            f += vertical * Mathf.Sin(time * Mathf.PI * 2f * evadeFrequency + evadePhase) * evadeForce;
            return f;
        }

        /// <summary>우주엔 절대 '위'가 없으므로 플레이어 기체의 위를 기준 (화면 기준 좌우 공전, 상하 회피).</summary>
        Vector3 SafeUp(Vector3 dir)
        {
            Vector3 up = player.up;
            if (Mathf.Abs(Vector3.Dot(dir, up)) > 0.98f) up = player.forward;
            return up;
        }

        void Face(Vector3 dir, Vector3 up)
        {
            body.MoveRotation(Quaternion.LookRotation(dir, up));
        }

        public void TakeDamage(float amount, string source)
        {
            if (health <= 0f) return;   // 같은 스텝 다중 피격 중복 방지
            health -= amount;
            if (health > 0f) return;
            DestroyedEvent?.Invoke(this);
            if (targetable != null) targetable.NotifyDestroyed();
            CombatLog.Post($"<color=#77ff99>TARGET DESTROYED</color>  {(targetable != null ? targetable.Designation : name)}  ({source})");
            CombatFx.Explosion(transform.position, new Color(1f, 0.55f, 0.2f, 0.9f), 4f, 0.45f);
            Destroy(gameObject);
        }
    }
}
