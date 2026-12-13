using DeltaAux.Flight;
using System;
using System.Collections.Generic;
using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>
    /// Live rounds (Godot bullet.gd). Kept in a list without GameObjects and drawn with GPU instancing.
    ///
    /// Every physics step:
    ///   · raycast this step's travel → if it hits an IDamageable (other faction), deal damage; hitting anything destroys the round
    ///   · enemy missile interception: shot down if the closest distance in missile-relative motion is within interceptRadius (same check as Godot)
    ///   · airburst rounds (burstRadius > 0, 30 mm Vulcan concept):
    ///       proximity fuze — explodes at the closest point if an enemy missile passes within burstRadius
    ///       time fuze — explodes when fuse (s) runs out (programmed with the predicted intercept time when locked)
    ///       explosion: enemy missiles within the radius are shot down with distance-based probability; enemy craft take fragment damage
    ///   · shells (FireShell, 120 mm smoothbore HE): no proximity fuze · interception. Explodes on impact · time fuze · end of range —
    ///       the directly hit target takes full round damage; enemies within the blast radius take distance-based damage (center 1 → edge edgeFraction); enemy missiles within the radius are shot down
    /// Rounds do not move in the step they are created; they fly from the next step (same as Godot physics rounds → matches the 1-tick delay in lead calculation).
    /// </summary>
    [DefaultExecutionOrder(-20)]
    public sealed class BulletSystem : MonoBehaviour
    {
        struct Bullet
        {
            public Vector3 pos, vel;
            public float life, damage;
            public int mask;
            public Faction faction;
            public string source;
            public bool fresh;   // creation step (not moved yet)
            public float width, length;   // draw size (0 = default)
            public float burstRadius;     // > 0 = airburst round
            public float fuse;            // > 0 = time fuze remaining (s)
            public bool shell;            // shell (HE) — blast damage = round damage × distance falloff
            public float edgeFraction;    // shell: damage ratio at the blast radius edge
            public Color blastColor;      // shell: explosion color
        }

        [Tooltip("Enemy missile interception radius (m)")]
        public float interceptRadius = 1.2f;
        [Tooltip("Round drawing: width / length (m)")]
        public float drawWidth = 0.12f;
        public float drawLength = 1.6f;

        [Header("Airburst")]
        [Tooltip("Missile kill probability at the burst center (per burst)")]
        [Range(0f, 1f)] public float burstKillChanceCenter = 0.85f;
        [Tooltip("Missile kill probability at the burst radius edge")]
        [Range(0f, 1f)] public float burstKillChanceEdge = 0.3f;
        [Tooltip("Fragment damage to craft = round damage × this value (falls to 0 toward the radius edge)")]
        public float burstSplashFactor = 0.6f;
        public Color burstColor = new Color(1f, 0.78f, 0.4f, 0.9f);
        [Tooltip("Max burst effects (per second) — thousands of rounds per minute, so not all are drawn")]
        public float burstFxPerSecond = 25f;
        float burstFxBudget;

        /// <summary>Airburst (position, missiles shot down) — for effects · logging.</summary>
        public event Action<Vector3, int> Burst;

        /// <summary>Hit on something that can take damage (target, source) — for session logging.</summary>
        public event Action<IDamageable, string> Hit;

        static BulletSystem instance;
        public static BulletSystem Instance
        {
            get
            {
                if (instance == null) instance = FindFirstObjectByType<BulletSystem>();
                if (instance == null) instance = new GameObject("BulletSystem (auto)").AddComponent<BulletSystem>();
                return instance;
            }
        }

        readonly List<Bullet> bullets = new List<Bullet>(256);
        Matrix4x4[] matrices = new Matrix4x4[256];

        public int Count => bullets.Count;

        void Awake()
        {
            if (instance == null) instance = this;
        }

        void OnEnable() => FloatingOrigin.Shifted += OnOriginShift;
        void OnDisable() => FloatingOrigin.Shifted -= OnOriginShift;

        void OnOriginShift(Vector3 delta)
        {
            for (int i = 0; i < bullets.Count; i++)
            {
                var b = bullets[i];
                b.pos += delta;
                bullets[i] = b;
            }
        }

        public void Fire(Vector3 origin, Vector3 dir, Vector3 inheritedVelocity, float speed, float lifetime,
                         float damage, Faction faction, int mask, string source, float width = 0f, float length = 0f)
        {
            bullets.Add(new Bullet
            {
                pos = origin,
                vel = inheritedVelocity + dir.normalized * speed,
                life = lifetime,
                damage = damage,
                mask = mask,
                faction = faction,
                source = source,
                fresh = true,
                width = width,
                length = length,
            });
        }

        /// <summary>Fires an airburst round: burstRadius (m) proximity fuze + fuse (s) time fuze (0 = no time fuze).</summary>
        public void FireAirburst(Vector3 origin, Vector3 dir, Vector3 inheritedVelocity, float speed, float lifetime,
                                 float damage, Faction faction, int mask, string source, float burstRadius, float fuse,
                                 float width = 0f, float length = 0f)
        {
            Fire(origin, dir, inheritedVelocity, speed, lifetime, damage, faction, mask, source, width, length);
            var b = bullets[bullets.Count - 1];
            b.burstRadius = Mathf.Max(burstRadius, 0f);
            b.fuse = fuse;
            bullets[bullets.Count - 1] = b;
        }

        /// <summary>
        /// Fires a shell (HE): explodes with blastRadius (m) on impact · time fuze (fuse s, 0 = none) · end of range.
        /// Damage: direct hit = damage, within the radius = damage × lerp(1, edgeFraction, distance/radius).
        /// </summary>
        public void FireShell(Vector3 origin, Vector3 dir, Vector3 inheritedVelocity, float speed, float lifetime,
                              float damage, Faction faction, int mask, string source, float blastRadius, float edgeFraction,
                              float fuse, Color blastColor, float width = 0f, float length = 0f)
        {
            Fire(origin, dir, inheritedVelocity, speed, lifetime, damage, faction, mask, source, width, length);
            var b = bullets[bullets.Count - 1];
            b.shell = true;
            b.burstRadius = Mathf.Max(blastRadius, 0.01f);
            b.edgeFraction = Mathf.Clamp01(edgeFraction);
            b.fuse = fuse;
            b.blastColor = blastColor;
            bullets[bullets.Count - 1] = b;
        }

        public void Clear() => bullets.Clear();

        /// <summary>Tests · debug: position of the i-th round.</summary>
        public Vector3 DebugBulletPosition(int i) => bullets[i].pos;

        void FixedUpdate()
        {
            float dt = Time.fixedDeltaTime;
            burstFxBudget = Mathf.Min(burstFxBudget + burstFxPerSecond * dt, 3f);
            for (int i = bullets.Count - 1; i >= 0; i--)
            {
                var b = bullets[i];
                if (b.fresh)
                {
                    b.fresh = false;
                    bullets[i] = b;
                    continue;
                }
                b.life -= dt;
                if (b.life <= 0f)
                {
                    if (b.shell) Detonate(b, b.pos, 0f, true);   // shell: self-destructs at the end of range
                    bullets.RemoveAt(i);
                    continue;
                }

                Vector3 step = b.vel * dt;
                if (b.shell) { }   // shell: no proximity fuze · interception (impact · time fuze · end of range)
                else if (b.burstRadius > 0f)
                {
                    // proximity fuze: at the point within this step where an enemy missile passes inside the burst radius
                    if (ProximityFuze(b, dt, out float k))
                    {
                        Detonate(b, b.pos + step * k, k * dt, true);
                        bullets.RemoveAt(i);
                        continue;
                    }
                }
                else if (b.faction == Faction.Player && Intercept(b, dt))
                {
                    bullets.RemoveAt(i);
                    continue;
                }
                if (Physics.Raycast(b.pos, step, out var hit, step.magnitude, b.mask, QueryTriggerInteraction.Ignore))
                {
                    var d = hit.collider.GetComponentInParent<IDamageable>();
                    if (d != null && d.Faction != b.faction && d.IsAlive)
                    {
                        Hit?.Invoke(d, b.source);
                        d.TakeDamage(b.damage, b.source);
                    }
                    if (b.burstRadius > 0f) Detonate(b, hit.point, hit.distance / Mathf.Max(b.vel.magnitude, 1f), false, d);
                    bullets.RemoveAt(i);
                    continue;
                }
                // time fuze: at the point within this step where time runs out
                if (b.burstRadius > 0f && b.fuse > 0f && b.fuse <= dt)
                {
                    Detonate(b, b.pos + step * (b.fuse / dt), b.fuse, true);
                    bullets.RemoveAt(i);
                    continue;
                }
                if (b.fuse > 0f) b.fuse -= dt;
                b.pos += step;
                bullets[i] = b;
            }
        }

        /// <summary>Enemy missile interception — closest distance of this step's round travel in the missile's frame.</summary>
        bool Intercept(in Bullet b, float dt)
        {
            var all = Targetable.All;
            for (int k = 0; k < all.Count; k++)
            {
                var t = all[k];
                if (!t.IsMissile || t.faction == b.faction || !t.IsAlive) continue;
                Vector3 a = b.pos - t.Position;
                Vector3 ab = (b.vel - t.Velocity) * dt;
                if (Ballistics.ClosestApproach(a, ab, out _) <= interceptRadius)
                {
                    t.Missile.ShootDown();
                    return true;
                }
            }
            return false;
        }

        /// <summary>Airburst proximity fuze: closest distance to an enemy missile this step ≤ burstRadius → step fraction k.</summary>
        bool ProximityFuze(in Bullet b, float dt, out float k)
        {
            k = 0f;
            var all = Targetable.All;
            for (int j = 0; j < all.Count; j++)
            {
                var t = all[j];
                if (!t.IsMissile || t.faction == b.faction || !t.IsAlive) continue;
                Vector3 a = b.pos - t.Position;
                Vector3 ab = (b.vel - t.Velocity) * dt;
                if (Ballistics.ClosestApproach(a, ab, out float s) <= b.burstRadius)
                {
                    k = Mathf.Clamp01(s);
                    return true;
                }
            }
            return false;
        }

        /// <summary>Airburst (tau = s from the start of this step to the burst): enemy missiles within the radius are shot down probabilistically (higher when closer), enemy craft take fragment damage.</summary>
        void Detonate(in Bullet b, Vector3 at, float tau, bool fx, IDamageable alreadyHit = null)
        {
            float r = Mathf.Max(b.burstRadius, 0.01f);
            int kills = 0;
            var all = Targetable.All;
            for (int j = all.Count - 1; j >= 0; j--)
            {
                var t = all[j];
                if (t == null || t.faction == b.faction || !t.IsAlive) continue;
                float d = Vector3.Distance(at, t.Position + t.Velocity * tau);   // target position at the burst time within the step
                if (d > r) continue;
                float f = d / r;
                if (t.IsMissile)
                {
                    if (b.shell)
                    {
                        if (t.Missile != null) { t.Missile.ShootDown(); kills++; }
                    }
                    else if (t.Missile != null && UnityEngine.Random.value < Mathf.Lerp(burstKillChanceCenter, burstKillChanceEdge, f))
                    {
                        t.Missile.ShootDown();
                        kills++;
                    }
                }
                else if (t.GetComponentInParent<IDamageable>() is IDamageable dmg && !ReferenceEquals(dmg, alreadyHit)
                         && dmg.Faction != b.faction && dmg.IsAlive)
                {
                    float amount = b.shell ? b.damage * Mathf.Lerp(1f, b.edgeFraction, f) : b.damage * burstSplashFactor * (1f - f);
                    if (amount > 0f)
                    {
                        Hit?.Invoke(dmg, b.source);
                        dmg.TakeDamage(amount, b.source);
                    }
                }
            }
            if (b.shell) CombatFx.Explosion(at, b.blastColor, r * 1.6f, 0.6f);   // shell explosions always shown (a bit larger than the radius)
            else if (fx && (kills > 0 || burstFxBudget >= 1f))
            {
                if (kills == 0) burstFxBudget -= 1f;
                CombatFx.Explosion(at, burstColor, r * 0.35f, 0.25f);
            }
            Burst?.Invoke(at, kills);
        }

        void Update()
        {
            int n = bullets.Count;
            if (n == 0) return;
            var fx = CombatFx.Instance;
            if (fx.bulletMaterial == null) return;
            if (matrices.Length < n) matrices = new Matrix4x4[Mathf.NextPowerOfTwo(n)];
            float lead = Time.time - Time.fixedTime;   // interpolate between physics steps (avoids stutter when render frames are denser)
            int m = 0;
            for (int i = 0; i < n; i++)
            {
                var b = bullets[i];
                if (b.vel.sqrMagnitude < 1e-4f) continue;
                Vector3 p = b.fresh ? b.pos : b.pos + b.vel * lead;
                matrices[m++] = Matrix4x4.TRS(p, Quaternion.LookRotation(b.vel), new Vector3(b.width > 0f ? b.width : drawWidth, b.width > 0f ? b.width : drawWidth, b.length > 0f ? b.length : drawLength));
            }
            if (m == 0) return;
            var rp = new RenderParams(fx.bulletMaterial) { shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off };
            Graphics.RenderMeshInstanced(rp, CombatFx.CubeMesh, 0, matrices, m);
        }
    }
}
