using System;
using System.Collections.Generic;
using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>미사일 성능 (Godot player_missile.tscn / enemy_missile.tscn 값).</summary>
    [Serializable]
    public sealed class MissileSpec
    {
        [Header("Flight")]
        public float initialSpeed = 180f;
        public float maxSpeed = 440f;
        public float acceleration = 320f;
        [Tooltip("최대 선회율 (rad/s). 선회 반경 ≈ 속도 / 선회율 — 속도 2배에 맞춰 2배 (선회 반경은 그대로)")]
        public float turnSpeed = 8f;
        [Tooltip("기동 한계 (G). 선회율 ≤ maxG·g / 속도 — 빠를수록 크게 돈다. 0 = 선회율(turnSpeed)만")]
        public float maxG = 35f;
        [Tooltip("목표가 기수에서 90° 이상 벗어나면 이 속도까지 감속")]
        public float minTurnSpeed = 70f;
        [Tooltip("발사 후 유도 시작까지 (s)")]
        public float armingDelay = 0.12f;
        [Tooltip("true: 리드 추적 / false: 순수 추적 (부스트로 회피하기 쉬움)")]
        public bool useLead = true;
        [Tooltip("탐색기 시야 반각 (°). 넘으면 락을 잃고 직진 → 회피 성공")]
        [Range(10f, 180f)] public float seekerHalfAngleDeg = 100f;

        [Header("Warhead")]
        public float damage = 1000f;
        public float proximityRadius = 3f;
        [Tooltip("표적이 미사일이면 자동으로 이 근접신관 반경 (m) — 작고 빠른 미사일은 직격이 어려움")]
        public float antiMissileProximityRadius = 15f;
        [Tooltip("maxDistance가 0일 때만: 이 시간(s)이 지나면 자폭")]
        public float lifetime = 12f;
        [Tooltip("이 거리(m)를 날아가면 자폭 (0 = 시간 기준 lifetime). 플레이어 미사일은 발사 때 락온 거리에 맞춰 정해짐")]
        public float maxDistance = 0f;
        [Tooltip("표적을 이 시간(s) 동안 못 찾으면 자폭 (표적 없음 · 시야 이탈 · 격추됨). 0 = 끔")]
        public float lostTargetSelfDestruct = 5f;

        [Header("Look")]
        public float length = 1.8f, radius = 0.25f;
        public Color bodyColor = new Color(0.85f, 0.88f, 0.92f);
        public Color explosionColor = new Color(1f, 0.6f, 0.2f, 0.9f);

        public static MissileSpec Player() => new MissileSpec();

        public static MissileSpec Enemy() => new MissileSpec
        {
            initialSpeed = 35f, maxSpeed = 110f, acceleration = 55f, turnSpeed = 2.2f, useLead = false,
            maxG = 0f, damage = 25f, lifetime = 60f, maxDistance = 4000f, length = 2.6f, radius = 0.45f,   // 4 km 날아가면 자폭
            bodyColor = new Color(0.9f, 0.25f, 0.2f),
        };
    }

    /// <summary>
    /// 유도 미사일 (Godot homing_missile.gd). 물리 엔진 없이 매 스텝 기수(+Z) 방향으로 직접 이동.
    ///   · 목표를 향해 회전하되 스텝당 min(turnSpeed, maxG·g / 속도) × dt 까지만 (선회 반경 · 기동 한계)
    ///   · 목표가 기수에서 벗어난 만큼 감속 (0° → maxSpeed, 90°+ → minTurnSpeed)
    ///   · 목표가 탐색기 시야(seekerHalfAngle) 밖 → 락 상실, 직진 후 자폭
    ///   · 명중: 이동 구간 레이 + 목표 근접 신관(상대 운동 최근접 거리) — 고속 정면 충돌도 지나치지 않음.
    ///     표적이 미사일이면 근접신관 반경을 antiMissileProximityRadius로 자동 전환 (요격)
    /// 적 미사일은 EnemyProjectile 레이어 트리거라 플레이어 시야 레이에 걸리고, 탄 · 미사일로 요격된다.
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

        /// <summary>미사일 하나 생성 (모양은 코드로 — 캡슐 몸체).</summary>
        /// <param name="maxDistance">0보다 크면 spec.maxDistance 대신 이 거리(m)를 날아가면 자폭.</param>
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
            var rb = go.AddComponent<Rigidbody>();   // 트리거가 레이캐스트에 걸리도록 (움직임은 직접)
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
            // 빗나감 → 자폭: 거리 제한이 있으면 날아간 거리, 없으면 시간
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
                Detonate(null);   // 표적 상실 자폭
                return;
            }

            if (armed && HasValidTarget &&
                Vector3.Angle(transform.forward, target.Position - transform.position) > spec.seekerHalfAngleDeg)
            {
                target = null;   // 탐색기 시야 이탈 → 락 상실, 이후 직진 후 자폭
                RaiseTargetLost();
            }

            if (armed && HasValidTarget)
            {
                Vector3 aim = spec.useLead ? PredictIntercept() : target.Position;
                float off = Vector3.Angle(transform.forward, aim - transform.position) * Mathf.Deg2Rad;
                speedCap = Mathf.Lerp(spec.maxSpeed, spec.minTurnSpeed, Mathf.Clamp01(off / (Mathf.PI * 0.5f)));
                SteerTowards(aim, dt);
            }

            // 가속, 또는 급선회 중이면 감속 (감속은 가속의 2배 — 에너지 손실)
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

            // 근접 신관: 이번 스텝 이동 구간 전체에서 목표와 가장 가까웠던 거리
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

        /// <summary>근접신관 반경: 표적이 미사일이면 요격용 큰 반경 (자동).</summary>
        public float FuzeRadius => HasValidTarget && target.IsMissile
            ? Mathf.Max(spec.antiMissileProximityRadius, spec.proximityRadius) : spec.proximityRadius;

        /// <summary>지금 속도에서 낼 수 있는 최대 선회율 (rad/s): turnSpeed와 G 한계 중 작은 쪽.</summary>
        public float TurnRate => spec.maxG > 0f ? Mathf.Min(spec.turnSpeed, spec.maxG * 9.81f / Mathf.Max(speed, 1f)) : spec.turnSpeed;

        /// <summary>목표의 현재 속도로 "도착할 즈음" 위치 예측 (단순 리드).</summary>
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
            if (Mathf.Abs(Vector3.Dot(dir, up)) > 0.99f) up = transform.right;   // 퇴화 방지
            Quaternion desired = Quaternion.LookRotation(dir, up);
            transform.rotation = Quaternion.RotateTowards(transform.rotation, desired, TurnRate * Mathf.Rad2Deg * dt);
        }

        /// <summary>요격당함 (탄 · 미사일).</summary>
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
                else if (sd != null && !ReferenceEquals(sd, this)) sd.ShootDown();   // 미사일로 미사일 요격
            }
            RaiseDetonated(hit);
            if (self != null) self.NotifyDestroyed();
            CombatFx.Explosion(transform.position, spec.explosionColor);
            Destroy(gameObject);
        }
    }
}
