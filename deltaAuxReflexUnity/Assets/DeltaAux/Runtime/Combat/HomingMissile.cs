using System;
using System.Collections.Generic;
using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>Missile performance (Godot player_missile.tscn / enemy_missile.tscn values).</summary>
    [Serializable]
    public sealed class MissileSpec
    {
        [Header("Flight")]
        public float initialSpeed = 180f;
        public float maxSpeed = 440f;
        public float acceleration = 320f;
        [Tooltip("Max turn rate (rad/s). Turn radius ≈ speed / turn rate — doubled to match the doubled speed (turn radius unchanged)")]
        public float turnSpeed = 8f;
        [Tooltip("Maneuver limit (G). Turn rate ≤ maxG·g / speed — the faster, the wider the turn. 0 = turn rate (turnSpeed) only")]
        public float maxG = 35f;
        [Tooltip("Decelerates to this speed when the target is 90° or more off the nose")]
        public float minTurnSpeed = 70f;
        [Tooltip("Time after launch before guidance starts (s)")]
        public float armingDelay = 0.12f;
        [Tooltip("true: lead pursuit / false: pure pursuit (easier to evade with boost)")]
        public bool useLead = true;
        [Tooltip("Seeker half-angle (°). Beyond it, the lock is lost and the missile flies straight → evasion succeeds")]
        [Range(10f, 180f)] public float seekerHalfAngleDeg = 100f;

        [Header("Warhead")]
        public float damage = 1000f;
        public float proximityRadius = 3f;
        [Tooltip("Automatically uses this proximity fuze radius (m) when the target is a missile — small fast missiles are hard to hit directly")]
        public float antiMissileProximityRadius = 15f;
        [Tooltip("Only when maxDistance is 0: self-destructs after this time (s)")]
        public float lifetime = 12f;
        [Tooltip("Self-destructs after flying this distance (m) (0 = time-based lifetime). Player missiles set it from the lock range at launch")]
        public float maxDistance = 0f;
        [Tooltip("Self-destructs if no target is found for this long (s) (no target · out of view · shot down). 0 = off")]
        public float lostTargetSelfDestruct = 5f;

        [Header("Look")]
        public float length = 1.8f, radius = 0.25f;
        public Color bodyColor = new Color(0.85f, 0.88f, 0.92f);
        public Color explosionColor = new Color(1f, 0.6f, 0.2f, 0.9f);

        public static MissileSpec Player() => new MissileSpec();

        public static MissileSpec Enemy() => new MissileSpec
        {
            initialSpeed = 35f, maxSpeed = 110f, acceleration = 55f, turnSpeed = 2.2f, useLead = false,
            maxG = 0f, damage = 25f, lifetime = 60f, maxDistance = 4000f, length = 2.6f, radius = 0.45f,   // self-destructs after 4 km
            bodyColor = new Color(0.9f, 0.25f, 0.2f),
        };
    }

    /// <summary>
    /// Homing missile (Godot homing_missile.gd). Moves directly along its nose (+Z) every step without the physics engine.
    ///   · turns toward the target, but only up to min(turnSpeed, maxG·g / speed) × dt per step (turn radius · maneuver limit)
    ///   · decelerates by how far the target is off the nose (0° → maxSpeed, 90°+ → minTurnSpeed)
    ///   · target outside the seeker field (seekerHalfAngle) → lock lost, flies straight, then self-destructs
    ///   · hit: ray over each step's travel + proximity fuze on the target (closest distance in relative motion) — even high-speed head-on passes are not missed.
    ///     If the target is a missile, the proximity radius automatically switches to antiMissileProximityRadius (interception)
    /// Enemy missiles are triggers on the EnemyProjectile layer, so they catch player sight rays and can be intercepted by rounds · missiles.
    /// </summary>
    public sealed class HomingMissile : MissileBase
    {
        public MissileSpec spec = new MissileSpec();

        float speed;
        public override float Speed => speed;
        public override Vector3 Velocity => transform.forward * speed;

        float age, noTargetTime;
        int sweepMask;
        Targetable self;

        static readonly Dictionary<Color, Material> bodyMaterials = new Dictionary<Color, Material>();

        /// <summary>Spawns one missile (shape built in code — capsule body).</summary>
        /// <param name="maxDistance">If greater than 0, self-destructs after flying this distance (m) instead of spec.maxDistance.</param>
        public static HomingMissile Launch(MissileSpec spec, Faction faction, Vector3 pos, Quaternion rot,
                                           Targetable target, Vector3 launchVelocity, float maxDistance = 0f)
        {
            CombatLayers.CheckLayers();
            var go = new GameObject(faction == Faction.Player ? "PlayerMissile" : "EnemyMissile");
            go.layer = CombatLayers.Layer(faction == Faction.Player ? CombatLayers.PlayerProjectile : CombatLayers.EnemyProjectile);
            go.transform.SetPositionAndRotation(pos, rot);

            var col = go.AddComponent<CapsuleCollider>();
            col.direction = 2;
            col.radius = spec.radius;
            col.height = spec.length;
            col.isTrigger = true;
            var rb = go.AddComponent<Rigidbody>();   // so the trigger is caught by raycasts (movement is direct)
            rb.isKinematic = true;
            rb.useGravity = false;

            var vis = new GameObject("Body");
            vis.transform.SetParent(go.transform, false);
            vis.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
            vis.transform.localScale = new Vector3(spec.radius * 2f, spec.length * 0.5f, spec.radius * 2f);
            vis.AddComponent<MeshFilter>().sharedMesh = CapsuleMesh;
            var mr = vis.AddComponent<MeshRenderer>();
            mr.sharedMaterial = BodyMaterial(spec.bodyColor);

            var m = go.AddComponent<HomingMissile>();
            m.spec = spec;
            m.faction = faction;
            m.target = target;
            m.MaxDistance = maxDistance > 0f ? maxDistance : spec.maxDistance;
            m.speed = spec.initialSpeed + Mathf.Max(Vector3.Dot(launchVelocity, go.transform.forward), 0f);

            var t = go.AddComponent<Targetable>();
            t.kind = ContactKind.Missile;
            t.faction = faction;
            return m;
        }

        static Mesh capsule;
        static Mesh CapsuleMesh
        {
            get
            {
                if (capsule != null) return capsule;
                var tmp = GameObject.CreatePrimitive(PrimitiveType.Capsule);
                capsule = tmp.GetComponent<MeshFilter>().sharedMesh;
                Destroy(tmp);
                return capsule;
            }
        }

        static Material BodyMaterial(Color c)
        {
            if (!bodyMaterials.TryGetValue(c, out var m) || m == null)
                bodyMaterials[c] = m = CombatFx.MakeUnlit(c, false);
            return m;
        }

        void Start()
        {
            self = GetComponent<Targetable>();
            sweepMask = faction == Faction.Player ? CombatLayers.PlayerShotMask : CombatLayers.EnemyShotMask;
        }

        public bool HasValidTarget => Targetable.Valid(target);

        void FixedUpdate()
        {
            if (Done) return;
            float dt = Time.fixedDeltaTime;
            age += dt;
            // miss → self-destruct: by distance flown if there is a distance limit, otherwise by time
            if (MaxDistance > 0f ? Traveled >= MaxDistance : age >= spec.lifetime)
            {
                Detonate(null);
                return;
            }
            float speedCap = spec.maxSpeed;
            bool armed = age >= spec.armingDelay;
            noTargetTime = HasValidTarget ? 0f : noTargetTime + dt;
            if (spec.lostTargetSelfDestruct > 0f && noTargetTime >= spec.lostTargetSelfDestruct)
            {
                Detonate(null);   // self-destruct after losing the target
                return;
            }

            if (armed && HasValidTarget &&
                Vector3.Angle(transform.forward, target.Position - transform.position) > spec.seekerHalfAngleDeg)
            {
                target = null;   // out of seeker view → lock lost, then flies straight and self-destructs
                RaiseTargetLost();
            }

            if (armed && HasValidTarget)
            {
                Vector3 aim = spec.useLead ? PredictIntercept() : target.Position;
                float off = Vector3.Angle(transform.forward, aim - transform.position) * Mathf.Deg2Rad;
                speedCap = Mathf.Lerp(spec.maxSpeed, spec.minTurnSpeed, Mathf.Clamp01(off / (Mathf.PI * 0.5f)));
                SteerTowards(aim, dt);
            }

            // accelerate, or decelerate during hard turns (deceleration is 2× acceleration — energy loss)
            speed = speed < speedCap
                ? Mathf.Min(speed + spec.acceleration * dt, speedCap)
                : Mathf.Max(speed - spec.acceleration * 2f * dt, speedCap);

            Vector3 from = transform.position;
            Vector3 step = transform.forward * Speed * dt;
            Vector3 to = from + step;
            Traveled += step.magnitude;
            if (Physics.Raycast(from, step, out var hit, step.magnitude, sweepMask, QueryTriggerInteraction.Ignore))
            {
                transform.position = hit.point;
                Detonate(hit.collider);
                return;
            }

            // proximity fuze: closest distance to the target over this step's whole travel
            if (armed && HasValidTarget)
            {
                Vector3 a = from - target.Position;
                Vector3 ab = (to - target.Position - target.Velocity * dt) - a;
                if (Ballistics.ClosestApproach(a, ab, out float k) <= FuzeRadius)
                {
                    transform.position = Vector3.Lerp(from, to, k);
                    Detonate(target);
                    return;
                }
            }
            transform.position = to;
        }

        /// <summary>Proximity fuze radius: a larger interception radius if the target is a missile (automatic).</summary>
        public float FuzeRadius => HasValidTarget && target.IsMissile
            ? Mathf.Max(spec.antiMissileProximityRadius, spec.proximityRadius) : spec.proximityRadius;

        /// <summary>Max turn rate at the current speed (rad/s): the smaller of turnSpeed and the G limit.</summary>
        public float TurnRate => spec.maxG > 0f ? Mathf.Min(spec.turnSpeed, spec.maxG * 9.81f / Mathf.Max(speed, 1f)) : spec.turnSpeed;

        /// <summary>Predicts where the target will be "around arrival" from its current velocity (simple lead).</summary>
        Vector3 PredictIntercept()
        {
            float ttg = Vector3.Distance(transform.position, target.Position) / Mathf.Max(Speed, 1f);
            return target.Position + target.Velocity * ttg;
        }

        void SteerTowards(Vector3 aim, float dt)
        {
            Vector3 to = aim - transform.position;
            if (to.sqrMagnitude < 1e-4f) return;
            Vector3 dir = to.normalized;
            Vector3 up = transform.up;
            if (Mathf.Abs(Vector3.Dot(dir, up)) > 0.99f) up = transform.right;   // avoid degeneracy
            Quaternion desired = Quaternion.LookRotation(dir, up);
            transform.rotation = Quaternion.RotateTowards(transform.rotation, desired, TurnRate * Mathf.Rad2Deg * dt);
        }

        /// <summary>Intercepted (by rounds · missiles).</summary>
        public override void ShootDown()
        {
            if (Done) return;
            RaiseShotDown();
            Detonate(null);
        }

        void Detonate(Component hit)
        {
            if (Done) return;
            Done = true;
            if (hit != null)
            {
                var d = hit.GetComponentInParent<IDamageable>();
                var sd = hit.GetComponentInParent<IShootDown>();
                if (d != null && d.Faction != faction && d.IsAlive) d.TakeDamage(spec.damage, "missile");
                else if (sd != null && !ReferenceEquals(sd, this)) sd.ShootDown();   // missile intercepting a missile
            }
            RaiseDetonated(hit);
            if (self != null) self.NotifyDestroyed();
            CombatFx.Explosion(transform.position, spec.explosionColor);
            Destroy(gameObject);
        }
    }
}
