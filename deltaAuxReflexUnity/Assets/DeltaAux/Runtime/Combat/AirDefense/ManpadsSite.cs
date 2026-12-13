using System;
using System.Collections.Generic;
using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>
    /// 휴대용 대공 미사일 (MANPADS) 사수 — 작은 지상 유닛. 메뉴 DeltaAux → Place Enemy → MANPADS.
    ///   패시브 적외선: 레이더 없음 → 발사 전에는 RWR 경보가 전혀 없음.
    ///   조건: 시야(지형 안 가림) · 거리 ≤ engagementRange · 고도(사수 기준) ≤ altitudeCeiling · 열 신호 충분(탐색기 irLockRange 기준)
    ///         → 이 조건을 lockTime(1.5 s) 동안 유지하면 발사. 조건이 깨지면 락 진행이 lockDecay 비율로 줄어듦.
    ///   미사일: MissileController + MissileData.CreateManpads() (짧고 강한 부스트 · 높은 G · 짙은 흰 연기, IR 탐색기 → 플레어 기만).
    ///   발사 후 모터가 타는 동안 기체의 IRST(RWR 통합)가 화염을 잡아 ThreatManager가 MANPADS_IR로 경보.
    /// 플레이어 무기로 파괴 가능 (Targetable Launcher · Enemy 레이어).
    /// </summary>
    public sealed class ManpadsSite : MonoBehaviour, IDamageable
    {
        [Header("Engagement")]
        [Tooltip("교전 거리 (m)")]
        public float engagementRange = 3000f;
        [Tooltip("사수보다 이만큼(m) 높은 표적까지 — 그 위는 미사일 에너지 부족")]
        public float altitudeCeiling = 2500f;
        [Tooltip("이보다 가까우면(m) 신관 · 발사 안전거리 부족으로 쏘지 않음")]
        public float minRange = 300f;
        [Tooltip("적외선 락온 유지 시간 (s) — 다 차면 발사")]
        public float lockTime = 1.5f;
        [Tooltip("조건이 깨졌을 때 락 진행 감소 속도 (× 시간)")]
        public float lockDecay = 2f;
        [Tooltip("열 신호 문턱 (1 = 탐색기 한계). 높이면 더 가깝거나 뜨거워야 락")]
        public float heatThreshold = 1.1f;
        [Tooltip("탐색 간격 (s)")]
        public float scanInterval = 0.25f;

        [Header("Missile")]
        [Tooltip("비우면 코드 기본 MANPADS (MissileData.CreateManpads)")]
        public MissileData missile;
        public int missilesLeft = 3;
        [Tooltip("재장전 (s)")]
        public float reloadTime = 10f;
        [Tooltip("발사 고각 가산 (°) — 표적 방향보다 살짝 위로 (초기 낙하 보상)")]
        public float launchLoftDeg = 4f;
        [Tooltip("발사 위치 (로컬, 사수 어깨)")]
        public Vector3 launchPoint = new Vector3(0.3f, 1.6f, 0.2f);

        [Header("Hull")]
        public float maxHealth = 6f;
        public bool buildModel = true;

        static readonly List<ManpadsSite> active = new List<ManpadsSite>();
        public static IReadOnlyList<ManpadsSite> Active => active;

        public event Action<MissileController> MissileLaunched;

        public Faction Faction => Faction.Enemy;
        public bool IsAlive => health > 0f;
        public Targetable Target { get; private set; }
        /// <summary>적외선 락 진행 (s, lockTime이 되면 발사).</summary>
        public float LockProgress { get; private set; }
        public bool IsLocking => Target != null && LockProgress > 0f;
        public IReadOnlyList<MissileController> InFlight => inFlight;
        public float ReloadLeft => cooldown;

        public string Status
        {
            get
            {
                if (!IsAlive) return "DESTROYED";
                if (Target == null) return $"MANPADS idle  [{missilesLeft} left]";
                return $"MANPADS IR lock {LockProgress:0.0}/{lockTime:0.0}s  {Target.Designation} {Vector3.Distance(transform.position, Target.Position):0} m" +
                       (cooldown > 0f ? $"  reload {cooldown:0.0}s" : "") + $"  [{missilesLeft} left]";
            }
        }

        Targetable self;
        float health, cooldown, scanLeft;
        bool conditionsOk;
        readonly List<MissileController> inFlight = new List<MissileController>();

        void OnEnable() => active.Add(this);
        void OnDisable() => active.Remove(this);

        void Awake()
        {
            health = maxHealth;
            if (missile == null) missile = MissileData.CreateManpads();
            int el = LayerMask.NameToLayer(CombatLayers.Enemy);
            if (el >= 0) gameObject.layer = el;
            if (buildModel && GetComponentInChildren<Renderer>() == null) BuildModel(null);
            if (GetComponent<Collider>() == null)
            {
                var bc = gameObject.AddComponent<BoxCollider>();
                bc.center = new Vector3(0f, 0.9f, 0f);
                bc.size = new Vector3(1.6f, 1.8f, 1.6f);
            }
            self = GetComponent<Targetable>();
            if (self == null)
            {
                self = gameObject.AddComponent<Targetable>();
                self.kind = ContactKind.Launcher;
                self.faction = Faction.Enemy;
            }
        }

        void FixedUpdate()
        {
            if (!IsAlive) return;
            float dt = Time.fixedDeltaTime;
            inFlight.RemoveAll(m => m == null || m.Done);
            if (cooldown > 0f) cooldown = Mathf.Max(cooldown - dt, 0f);

            scanLeft -= dt;
            if (scanLeft <= 0f)
            {
                scanLeft = scanInterval;
                if (!CanEngage(Target)) Target = PickTarget();
                conditionsOk = CanEngage(Target);
            }
            if (Target != null && conditionsOk && missilesLeft > 0)
            {
                if (Target != null) FaceTowards(Target.Position, dt);
                LockProgress += dt;
                if (LockProgress >= lockTime && cooldown <= 0f) Launch();
            }
            else
            {
                LockProgress = Mathf.Max(LockProgress - dt * lockDecay, 0f);
                if (LockProgress <= 0f && !CanEngage(Target)) Target = null;
            }
        }

        Targetable PickTarget()
        {
            Targetable best = null;
            float bestD = float.MaxValue;
            foreach (var t in Targetable.All)
            {
                if (!t.IsAlive || t.IsMissile || t.faction == Faction.Enemy) continue;
                float d = Vector3.Distance(transform.position, t.Position);
                if (d < bestD && CanEngage(t)) { bestD = d; best = t; }
            }
            return best;
        }

        /// <summary>지금 이 표적에 적외선 락을 걸 수 있음 (시야 · 거리 · 고도 · 열).</summary>
        public bool CanEngage(Targetable t)
        {
            if (!Targetable.Valid(t) || t.IsMissile || t.faction == Faction.Enemy) return false;
            Vector3 eye = transform.TransformPoint(launchPoint);
            Vector3 d = t.Position - eye;
            float dist = d.magnitude;
            if (dist > engagementRange || dist < minRange) return false;
            if (t.Position.y - transform.position.y > altitudeCeiling) return false;
            if (Physics.Linecast(eye + d / dist * 2f, t.Position, out var hit, MissileController.TerrainMask, QueryTriggerInteraction.Ignore)
                && hit.collider.GetComponentInParent<Targetable>() != t) return false;
            return HeatSignal(t, eye, dist) >= heatThreshold;
        }

        /// <summary>탐색기 기준 열 신호 (1 = 한계) — MissileController.IrIntensity와 같은 식 (열 ÷ (거리/irLockRange)²).</summary>
        float HeatSignal(Targetable t, Vector3 eye, float dist)
        {
            float heat = SignatureProfile.HeatOf(t, eye);
            float k = dist / Mathf.Max(missile.irLockRange, 1f);
            return heat / Mathf.Max(k * k, 1e-6f);
        }

        void FaceTowards(Vector3 p, float dt)
        {
            Vector3 d = p - transform.position;
            d.y = 0f;
            if (d.sqrMagnitude < 1f) return;
            transform.rotation = Quaternion.RotateTowards(transform.rotation, Quaternion.LookRotation(d), 120f * dt);
        }

        /// <summary>조건 무시하고 지금 표적(없으면 가장 가까운 상대 기체)에 한 발 — 테스트 트리거용.</summary>
        public MissileController ForceLaunch(Targetable target = null)
        {
            if (!IsAlive || missilesLeft <= 0) return null;
            if (target != null) Target = target;
            if (Target == null) Target = PickTarget();
            if (Target == null)
                foreach (var t in Targetable.All)
                    if (t.IsAlive && !t.IsMissile && t.faction != Faction.Enemy) { Target = t; break; }
            return Target != null ? Launch() : null;
        }

        MissileController Launch()
        {
            var target = Target;
            Vector3 pos = transform.TransformPoint(launchPoint);
            Vector3 to = (target.Position - pos).normalized;
            Vector3 axis = Vector3.Cross(to, Vector3.up);
            Vector3 dir = axis.sqrMagnitude > 1e-6f ? Quaternion.AngleAxis(-launchLoftDeg, axis.normalized) * to : to;
            var m = MissileController.Launch(missile, Faction.Enemy, pos, Quaternion.LookRotation(dir), Vector3.zero, target);
            missilesLeft--;
            cooldown = reloadTime;
            LockProgress = 0f;
            inFlight.Add(m);
            MissileLaunched?.Invoke(m);
            CombatLog.Post($"<color=#ff4433>MANPADS LAUNCH</color>  {Vector3.Distance(pos, target.Position):0} m");
            return m;
        }

        public void TakeDamage(float amount, string source)
        {
            if (!IsAlive) return;
            health -= amount;
            if (health > 0f) return;
            CombatLog.Post($"<color=#77ff99>MANPADS DESTROYED</color>  {self.Designation}");
            self.NotifyDestroyed();
            CombatFx.Explosion(transform.position + Vector3.up, new Color(1f, 0.6f, 0.25f, 0.9f), 5f, 0.5f);
            Destroy(gameObject, 0.1f);
        }

        /// <summary>임시 도형: 사수 + 발사관 + 모래주머니 (에디터 프리팹 빌더도 씀).</summary>
        public void BuildModel(Material mat, Material dark = null)
        {
            if (dark == null) dark = mat != null ? mat : CombatFx.MakeUnlit(new Color(0.23f, 0.24f, 0.21f), false);
            if (mat == null) mat = CombatFx.MakeUnlit(new Color(0.38f, 0.42f, 0.32f), false);
            Part(PrimitiveType.Capsule, new Vector3(0f, 0.9f, 0f), new Vector3(0.55f, 0.9f, 0.55f), mat, transform);       // 사수
            var tube = Part(PrimitiveType.Cylinder, new Vector3(0.3f, 1.6f, 0.2f), new Vector3(0.12f, 0.8f, 0.12f), dark, transform);
            tube.localRotation = Quaternion.Euler(70f, 0f, 0f);                                                             // 발사관
            Part(PrimitiveType.Cube, new Vector3(0f, 0.3f, 0.9f), new Vector3(1.6f, 0.6f, 0.4f), dark, transform);          // 엄폐물
        }

        static Transform Part(PrimitiveType type, Vector3 pos, Vector3 scale, Material mat, Transform parent)
        {
            var go = GameObject.CreatePrimitive(type);
            var c = go.GetComponent<Collider>();
            if (Application.isPlaying) Destroy(c); else DestroyImmediate(c);
            go.transform.SetParent(parent, false);
            go.transform.localPosition = pos;
            go.transform.localScale = scale;
            go.GetComponent<MeshRenderer>().sharedMaterial = mat;
            return go.transform;
        }
    }
}
