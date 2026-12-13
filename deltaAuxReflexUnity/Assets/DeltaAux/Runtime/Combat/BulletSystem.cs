using DeltaAux.Flight;
using System;
using System.Collections.Generic;
using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>
    /// 실탄 (Godot bullet.gd). 게임오브젝트 없이 목록으로 관리하고 GPU 인스턴싱으로 그린다.
    ///
    /// 물리 스텝마다:
    ///   · 이번 스텝 이동 구간을 레이캐스트 → 맞은 것이 IDamageable(다른 진영)이면 피해, 무엇이든 맞으면 소멸
    ///   · 적 미사일 요격: 미사일 기준 상대 운동의 최근접 거리가 interceptRadius 이내면 격추 (Godot과 같은 판정)
    ///   · 공중 폭발탄 (burstRadius > 0, 발칸 30 mm 컨셉):
    ///       근접신관 — 적 미사일이 burstRadius 안을 스치면 그 최근접점에서 폭발
    ///       시한신관 — fuse(s)가 다 되면 폭발 (락온 시 예측 요격 시간으로 프로그래밍)
    ///       폭발: 반경 안 적 미사일은 거리에 따라 확률 격추, 적 기체는 파편 피해
    ///   · 포탄 (FireShell, 120 mm 활강포 고폭탄): 근접신관 · 요격 판정 없음. 착탄 · 시한신관 · 사거리 끝에서 폭발 —
    ///       직격 대상은 탄 피해 전부, 폭발 반경 안 적은 거리에 따라 피해 (중심 1 → 반경 끝 edgeFraction), 반경 안 적 미사일은 격추
    /// 생성된 스텝에는 움직이지 않고 다음 스텝부터 난다 (Godot 물리탄과 같음 → 리드 계산의 1틱 지연과 일치).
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
            public bool fresh;   // 생성 스텝 (아직 안 움직임)
            public float width, length;   // 그리기 크기 (0 = 기본)
            public float burstRadius;     // > 0 = 공중 폭발탄
            public float fuse;            // > 0 = 시한신관 남은 시간 (s)
            public bool shell;            // 포탄 (고폭탄) — 폭발 피해 = 탄 피해 × 거리 감쇠
            public float edgeFraction;    // 포탄: 폭발 반경 끝 피해 비율
            public Color blastColor;      // 포탄: 폭발 색
        }

        [Tooltip("적 미사일 요격 판정 반경 (m)")]
        public float interceptRadius = 1.2f;
        [Tooltip("탄 그리기: 굵기 / 길이 (m)")]
        public float drawWidth = 0.12f;
        public float drawLength = 1.6f;

        [Header("공중 폭발탄 (Airburst)")]
        [Tooltip("폭발 중심에서의 미사일 격추 확률 (폭발 한 번)")]
        [Range(0f, 1f)] public float burstKillChanceCenter = 0.85f;
        [Tooltip("폭발 반경 끝에서의 미사일 격추 확률")]
        [Range(0f, 1f)] public float burstKillChanceEdge = 0.3f;
        [Tooltip("폭발 파편이 기체에 주는 피해 = 탄 피해 × 이 값 (반경 끝으로 갈수록 0)")]
        public float burstSplashFactor = 0.6f;
        public Color burstColor = new Color(1f, 0.78f, 0.4f, 0.9f);
        [Tooltip("폭발 연출 최대 개수 (초당) — 분당 수천 발이라 전부 그리지 않음")]
        public float burstFxPerSecond = 25f;
        float burstFxBudget;

        /// <summary>공중 폭발 (위치, 격추한 미사일 수) — 연출 · 기록용.</summary>
        public event Action<Vector3, int> Burst;

        /// <summary>데미지를 받을 수 있는 대상에 명중 (대상, 출처) — 세션 기록용.</summary>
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

        /// <summary>공중 폭발탄 발사: burstRadius(m) 근접신관 + fuse(s) 시한신관 (0 = 시한신관 없음).</summary>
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
        /// 포탄 (고폭탄) 발사: 착탄 · 시한신관(fuse s, 0 = 없음) · 사거리 끝에서 blastRadius(m) 폭발.
        /// 피해: 직격 = damage, 반경 안 = damage × lerp(1, edgeFraction, 거리/반경).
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

        /// <summary>테스트 · 디버그: i번째 탄 위치.</summary>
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
                    if (b.shell) Detonate(b, b.pos, 0f, true);   // 포탄: 사거리 끝에서 자폭
                    bullets.RemoveAt(i);
                    continue;
                }

                Vector3 step = b.vel * dt;
                if (b.shell) { }   // 포탄: 근접신관 · 요격 없음 (착탄 · 시한신관 · 사거리 끝)
                else if (b.burstRadius > 0f)
                {
                    // 근접신관: 이번 스텝 안에서 적 미사일이 폭발 반경 안을 스치면 그 지점에서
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
                // 시한신관: 이번 스텝 안에 시간이 다 되면 그 지점에서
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

        /// <summary>적 미사일 요격 — 미사일에 붙은 좌표계에서 이번 스텝 탄 이동 구간의 최근접 거리.</summary>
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

        /// <summary>공중 폭발탄 근접신관: 적 미사일에 대한 이번 스텝 최근접 거리 ≤ burstRadius → 스텝 비율 k.</summary>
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

        /// <summary>공중 폭발 (tau = 이번 스텝 시작부터 폭발까지 s): 반경 안 적 미사일은 확률 격추 (가까울수록 높음), 적 기체는 파편 피해.</summary>
        void Detonate(in Bullet b, Vector3 at, float tau, bool fx, IDamageable alreadyHit = null)
        {
            float r = Mathf.Max(b.burstRadius, 0.01f);
            int kills = 0;
            var all = Targetable.All;
            for (int j = all.Count - 1; j >= 0; j--)
            {
                var t = all[j];
                if (t == null || t.faction == b.faction || !t.IsAlive) continue;
                float d = Vector3.Distance(at, t.Position + t.Velocity * tau);   // 스텝 안 폭발 시각의 표적 위치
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
            if (b.shell) CombatFx.Explosion(at, b.blastColor, r * 1.6f, 0.6f);   // 포탄 폭발은 항상 (반경보다 조금 크게)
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
            float lead = Time.time - Time.fixedTime;   // 물리 스텝 사이 보간 (렌더 프레임이 더 촘촘할 때 덜컥임 방지)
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
