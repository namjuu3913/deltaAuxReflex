using DeltaAux.Flight;
using System;
using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>
    /// Enemy swarm bot (Godot enemy_bot.gd).
    ///   distance > far   → approach the player
    ///   distance < near  → break away
    ///   in between       → orbit + sine-wave vertical evasion + spring toward the preferred distance
    /// Always faces the player. With an engagement radius (engageRange), waits at its placement position while the player is outside it.
    /// Terrain avoidance will be reattached once a new map exists (the Godot version was HTerrain-only).
    /// </summary>
    [RequireComponent(typeof(Rigidbody))]
    public class EnemyBot : MonoBehaviour, IDamageable
    {
        [Header("Distance")]
        public float preferredDistance = 50f;
        public float nearDistance = 40f;
        public float farDistance = 60f;

        [Header("Forces")]
        [Tooltip("Approach/break-away thrust (N). Terminal speed ≈ force / (mass × damping 2)")]
        public float approachForce = 40f;
        public float orbitForce = 25f;
        [Tooltip("Spring pulling toward preferred within the comfortable range (N/m)")]
        public float distanceSpring = 1.5f;
        public float evadeForce = 50f;
        public float evadeFrequency = 0.5f;

        [Header("Combat")]
        public float maxHealth = 1f;

        [Header("Engagement")]
        [Tooltip("Engage when the player comes within this distance. 0 = always pursue")]
        public float engageRange = 0f;
        [Tooltip("Disengage distance = engageRange × this value")]
        public float disengageFactor = 1.4f;
        [Tooltip("Spring returning to the placement position while waiting (1/s²)")]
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
            body.freezeRotation = true;          // rotation is decided by code (Godot lock_rotation)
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

        /// <summary>Resets health to maxHealth (after changing the value in code).</summary>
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
            // orbit tangent (toward player × up) + distance spring + sine-wave vertical evasion
            Vector3 tangent = Vector3.Cross(dir, up).normalized * orbitSign;
            Vector3 f = tangent * orbitForce;
            f += dir * (dist - preferredDistance) * distanceSpring;
            Vector3 vertical = (up - dir * Vector3.Dot(dir, up)).normalized;
            f += vertical * Mathf.Sin(time * Mathf.PI * 2f * evadeFrequency + evadePhase) * evadeForce;
            return f;
        }

        /// <summary>Space has no absolute 'up', so the player ship's up is the reference (screen-relative left/right orbit, up/down evasion).</summary>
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
            if (health <= 0f) return;   // avoid duplicate kills from multiple hits in the same step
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
