using System;
using System.Collections.Generic;
using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>SPAAG 사격 통제 상태.</summary>
    public enum SpaagMode
    {
        /// <summary>탐색 레이더로 표적을 찾는 중 (레이더 송신 — RWR에 "AAA" 탐색).</summary>
        Search,
        /// <summary>레이더 락온 · 레이더 조준 사격 (RWR "AAA" 락온).</summary>
        Radar,
        /// <summary>레이더가 노치 · 클러터 · 채프로 끊겨 광학 조준으로 전환 — 레이더 침묵, RWR 경보 없음, 사거리 · 정확도 ↓.</summary>
        Optical,
    }

    /// <summary>
    /// 자주 대공포 (SPAAG). 메뉴 DeltaAux → Place Enemy → SPAAG.
    ///   레이더 모드: 사격 통제 레이더(RadarSensor) STT 락 → 추적 위치 · 속도로 1차 선형 리드(LeadSolver, 가속도 0) → 쌍열포 점사.
    ///   광학 모드: 노치 · 클러터 · 채프로 레이더 락이 깨지면 레이더를 끄고(송신 중지 → RWR 무경보) 광학 추적.
    ///             사거리 opticalRange로 줄고, 속도를 위치 차분으로 늦게 추정 + 분산 ↑ → 정확도 약간 ↓.
    ///   탄: BallisticWeapon 두 문 (900~1100 m/s, 예광탄 · 근접 탄 이벤트). 채프 · 플레어로 기만되지 않음 —
    ///       피하려면 측면 요동(Jink — 탄 비행 시간 동안 위치를 바꿈) 또는 지형 차폐.
    ///   ThreatManager가 레이더 락 · 사격을 AAA_Radar, 광학 사격(근접 탄을 본 뒤)을 AAA_Optical로 읽는다.
    /// 플레이어 무기로 파괴 가능 (Targetable Launcher · Enemy 레이어).
    /// </summary>
    public sealed class SpaagSite : MonoBehaviour, IDamageable
    {
        [Header("Engagement")]
        [Tooltip("레이더 모드 교전(사격) 거리 (m)")]
        public float engagementRange = 2000f;
        [Tooltip("탐색 레이더 거리 (m) — 이 안이면 RWR에 탐색으로 보이고 락온 시도, 사격은 engagementRange 안에서만")]
        public float radarSearchRange = 4000f;
        [Tooltip("광학 모드 교전 거리 (m)")]
        public float opticalRange = 1200f;
        [Tooltip("포신 최저 · 최고 고각 (°)")]
        public float minElevationDeg = -3f, maxElevationDeg = 85f;
        [Tooltip("포탑 선회 속도 (°/s)")]
        public float traverseRateDeg = 80f;
        [Tooltip("포신 고각 속도 (°/s)")]
        public float elevationRateDeg = 60f;
        [Tooltip("겨눔 오차가 이 각도(°) 안이면 사격")]
        public float fireConeDeg = 2f;

        [Header("Gun (쌍열)")]
        [Range(900f, 1100f)] public float muzzleVelocity = 1000f;
        [Tooltip("포신 하나의 분당 발사 수")]
        public float roundsPerMinutePerBarrel = 900f;
        [Tooltip("점사 시간 (s)")]
        public float burstTime = 1.2f;
        [Tooltip("점사 뒤 냉각 (s)")]
        public float burstCooldown = 1.5f;
        public float damage = 3f;
        [Tooltip("레이더 모드 분산 (MOA)")]
        public float dispersionMoa = 4f;
        [Tooltip("탄 항력 계수 k (1/m)")]
        public float bulletDragK = 0.00035f;
        public float roundLifetime = 4.5f;
        [Tooltip("예광탄 간격 (발)")]
        public int tracerEvery = 2;
        public Color tracerColor = new Color(1f, 0.82f, 0.3f, 1f);
        public float tracerLength = 22f, tracerWidth = 0.5f;
        [Tooltip("표적 곁을 이 거리(m) 안으로 스치면 근접 탄 (충격파 · 섬광)")]
        public float nearMissRadius = 30f;

        [Header("Radar (사격 통제)")]
        [Tooltip("도플러 노치 — 시선 속도가 이 값(m/s) 아래면 레이더가 놓침")]
        public float radarNotchSpeed = 30f;
        [Tooltip("락을 잃으면 다시 시도하는 간격 (s)")]
        public float relockInterval = 0.5f;
        [Tooltip("락온 뒤 사격 해 계산까지 (s)")]
        public float radarSettleTime = 0.5f;

        [Header("Optical backup")]
        public bool opticalBackup = true;
        [Tooltip("광학 전환 후 첫 사격까지 (s)")]
        public float opticalAcquireTime = 0.8f;
        [Tooltip("광학 모드 분산 배율")]
        public float opticalDispersionMultiplier = 1.8f;
        [Tooltip("광학 추적 속도 추정 평활 (작을수록 늦게 따라감 → 기동 중 리드 오차)")]
        [Range(0.02f, 1f)] public float opticalVelocitySmoothing = 0.12f;
        [Tooltip("광학 모드 중 레이더 재락 시도 간격 (s)")]
        public float radarRetryInterval = 3f;

        [Header("Hull")]
        public float maxHealth = 25f;
        public bool buildModel = true;
        [Tooltip("선회 포탑 (Y축) — BuildModel이 채움")]
        public Transform turret;
        [Tooltip("포가 (로컬 X축 고각) — BuildModel이 채움")]
        public Transform mount;
        [Tooltip("총구 (mount 자식) — BuildModel이 채움")]
        public Transform[] muzzles;

        static readonly List<SpaagSite> active = new List<SpaagSite>();
        public static IReadOnlyList<SpaagSite> Active => active;
        /// <summary>근접 탄 (사수, 표적, 위치, 거리 m) — 콕핏 음향 · 연출.</summary>
        public static event Action<SpaagSite, Targetable, Vector3, float> NearMissed;

        public event Action<SpaagMode, SpaagMode> ModeChanged;

        public Faction Faction => Faction.Enemy;
        public bool IsAlive => health > 0f;
        public SpaagMode Mode { get; private set; } = SpaagMode.Search;
        public Targetable Target { get; private set; }
        public RadarSensor Radar => radar;
        public IReadOnlyList<BallisticWeapon> Guns => guns;
        public LeadSolution LastLead { get; private set; }
        /// <summary>지금 리드 계산에 쓰는 표적 위치 · 속도 (레이더 추적 또는 광학 추정).</summary>
        public Vector3 TrackPosition { get; private set; }
        public Vector3 TrackVelocity { get; private set; }
        public bool Firing { get; private set; }
        public bool InBurstCooldown => coolLeft > 0f;
        /// <summary>마지막 근접 탄 시각 (Time.time, 없으면 -∞).</summary>
        public float LastNearMissTime { get; private set; } = float.NegativeInfinity;
        public Targetable LastNearMissTarget { get; private set; }
        /// <summary>지금 사거리 (모드별).</summary>
        public float CurrentRange => Mode == SpaagMode.Optical ? opticalRange : engagementRange;

        /// <summary>최근 0.6 s 안에 t를 향해 쏨.</summary>
        public bool IsEngaging(Targetable t) => t != null && Target == t && Time.time - lastFire < 0.6f;
        /// <summary>사격 통제 레이더가 t를 락온하고 송신 중 (RWR "AAA").</summary>
        public bool RadarLocking(Targetable t) => radar != null && Mode == SpaagMode.Radar && radar.IsLocking(t);

        public string Status
        {
            get
            {
                if (!IsAlive) return "DESTROYED";
                string tgt = Target != null ? $"{Target.Designation} {Vector3.Distance(transform.position, Target.Position):0} m" : "-";
                string gun = Firing ? "FIRING" : coolLeft > 0f ? $"cool {coolLeft:0.0}s" : "ready";
                return $"SPAAG {Mode}  {tgt}  {gun}" + (Mode == SpaagMode.Search && radar != null ? $"  ({radar.LastLoss})" : "");
            }
        }

        RadarSensor radar;
        readonly List<BallisticWeapon> guns = new List<BallisticWeapon>();
        Targetable self;
        float health, relockLeft, settle, burstLeft, coolLeft, retryLeft, opticalHeld, lastFire = -99f;
        Vector3 lastSeenPos;
        bool haveSeen;

        void OnEnable() => active.Add(this);
        void OnDisable() => active.Remove(this);

        void Awake()
        {
            health = maxHealth;
            int el = LayerMask.NameToLayer(CombatLayers.Enemy);
            if (el >= 0) gameObject.layer = el;
            if (buildModel && GetComponentInChildren<Renderer>() == null) BuildModel(null);
            if (turret == null) turret = transform;
            if (mount == null) mount = turret;
            if (GetComponent<Collider>() == null)
            {
                var bc = gameObject.AddComponent<BoxCollider>();
                bc.center = new Vector3(0f, 1.6f, 0f);
                bc.size = new Vector3(3.6f, 3.2f, 6.6f);
            }
            self = GetComponent<Targetable>();
            if (self == null)
            {
                self = gameObject.AddComponent<Targetable>();
                self.kind = ContactKind.Launcher;
                self.faction = Faction.Enemy;
            }
            radar = GetComponentInChildren<RadarSensor>();
            if (radar == null)
            {
                var rg = new GameObject("FireControlRadar");
                rg.transform.SetParent(turret, false);
                rg.transform.localPosition = new Vector3(0f, 1.6f, -1f);
                radar = rg.AddComponent<RadarSensor>();
                radar.azimuthHalfDeg = 180f;
                radar.elevationHalfDeg = 88f;
                radar.searchInterval = 0.5f;
            }
            radar.faction = Faction.Enemy;
            radar.maxRange = Mathf.Max(radarSearchRange, engagementRange);
            radar.notchSpeed = radarNotchSpeed;

            guns.AddRange(GetComponentsInChildren<BallisticWeapon>());
            if (guns.Count == 0)
            {
                if (muzzles == null || muzzles.Length == 0) muzzles = new[] { mount };
                foreach (var m in muzzles)
                {
                    var g = m.gameObject.AddComponent<BallisticWeapon>();
                    g.muzzle = m;
                    guns.Add(g);
                }
            }
            foreach (var g in guns)
            {
                g.faction = Faction.Enemy;
                g.NearMiss += (p, d) => OnNearMiss(p, d);
            }
            ApplyGunSettings();
        }

        void OnValidate()
        {
            if (Application.isPlaying && guns.Count > 0) ApplyGunSettings();
        }

        /// <summary>인스펙터 값 → 포신 (광학 모드 분산 배율 포함).</summary>
        void ApplyGunSettings()
        {
            float disp = dispersionMoa * (Mode == SpaagMode.Optical ? opticalDispersionMultiplier : 1f);
            foreach (var g in guns)
            {
                g.muzzleVelocity = muzzleVelocity;
                g.roundsPerMinute = roundsPerMinutePerBarrel;
                g.damage = damage;
                g.dispersionMoa = disp;
                g.dragK = bulletDragK;
                g.lifetime = roundLifetime;
                g.tracerEvery = tracerEvery;
                g.tracerColor = tracerColor;
                g.tracerLength = tracerLength;
                g.tracerWidth = tracerWidth;
                g.tracerPoolSize = Mathf.Max(g.tracerPoolSize, 96);
                g.nearMissRadius = nearMissRadius;
                g.nearMissTarget = Target;
            }
            if (radar != null)
            {
                radar.maxRange = Mathf.Max(radarSearchRange, engagementRange);
                radar.notchSpeed = radarNotchSpeed;
            }
        }

        void FixedUpdate()
        {
            if (!IsAlive) return;
            float dt = Time.fixedDeltaTime;
            Firing = false;
            if (coolLeft > 0f) coolLeft = Mathf.Max(coolLeft - dt, 0f);
            switch (Mode)
            {
                case SpaagMode.Search: UpdateSearch(dt); break;
                case SpaagMode.Radar: UpdateRadar(dt); break;
                case SpaagMode.Optical: UpdateOptical(dt); break;
            }
        }

        // ─────────────────────────────────────────────
        //  모드별
        // ─────────────────────────────────────────────

        void UpdateSearch(float dt)
        {
            radar.Emitting = true;
            if (turret != transform) turret.Rotate(0f, 30f * dt, 0f, Space.World);   // 탐색 중 천천히 둘러봄
            relockLeft -= dt;
            if (relockLeft > 0f) return;
            relockLeft = relockInterval;
            radar.Scan();
            Targetable best = null;
            float bestD = float.MaxValue;
            foreach (var t in radar.Contacts)
            {
                if (t.IsMissile || t.faction == Faction.Enemy) continue;
                float d = Vector3.Distance(transform.position, t.Position);
                if (d < bestD) { bestD = d; best = t; }
            }
            if (best != null && radar.Lock(best))
            {
                EnterRadar(best);
                return;
            }
            // 레이더로 못 봄: 노치 · 클러터 때문이고 광학으로 보이면 바로 광학 사격
            if (!opticalBackup) return;
            var c = ClosestOpposing(opticalRange);
            if (c == null) return;
            var why = radar.Evaluate(c).reason;
            if (IsRadarDefeat(why) && OpticalVisible(c)) EnterOptical(c);
        }

        void UpdateRadar(float dt)
        {
            if (!radar.IsTracking || radar.LockedTarget == null)
            {
                var lost = Target;
                var why = radar.LockedTarget == null && radar.SeducedBy != null ? RadarLoss.Chaff : radar.LastLoss;
                radar.Unlock();
                if (opticalBackup && Targetable.Valid(lost) && IsRadarDefeat(why) && OpticalVisible(lost))
                    EnterOptical(lost);   // 대공포는 채프 · 노치에 안 속음 — 눈으로 계속
                else
                    SetMode(SpaagMode.Search, null);
                return;
            }
            settle += dt;
            TrackPosition = radar.TrackPosition;
            TrackVelocity = radar.TrackVelocity;
            AimAndFire(dt, engagementRange, settle >= radarSettleTime);
        }

        void UpdateOptical(float dt)
        {
            var t = Target;
            if (!Targetable.Valid(t) || !OpticalVisible(t))
            {
                SetMode(SpaagMode.Search, null);
                return;
            }
            // 광학 추적: 위치는 보이지만 속도는 위치 차분을 평활해 늦게 추정 → 급기동하면 리드가 늦음
            Vector3 p = t.Position;
            if (haveSeen && dt > 0f)
                TrackVelocity = Vector3.Lerp(TrackVelocity, (p - lastSeenPos) / dt, opticalVelocitySmoothing);
            lastSeenPos = p;
            haveSeen = true;
            TrackPosition = p;
            opticalHeld += dt;

            retryLeft -= dt;
            if (retryLeft <= 0f)
            {
                retryLeft = radarRetryInterval;
                radar.Emitting = true;   // 순간 송신으로 재락 시도
                if (radar.Lock(t)) { EnterRadar(t); return; }
                radar.Emitting = false;
            }
            AimAndFire(dt, opticalRange, opticalHeld >= opticalAcquireTime);
        }

        void EnterRadar(Targetable t)
        {
            radar.Emitting = true;
            settle = 0f;
            SetMode(SpaagMode.Radar, t);
            CombatLog.Post($"<color=#ff7755>AAA RADAR LOCK</color>  {self.Designation}");
        }

        void EnterOptical(Targetable t)
        {
            radar.Unlock();
            radar.Emitting = false;   // 레이더 침묵 → RWR 무경보
            opticalHeld = 0f;
            retryLeft = radarRetryInterval;
            haveSeen = true;
            lastSeenPos = t.Position;
            TrackPosition = t.Position;
            TrackVelocity = t.Velocity * 0.5f;   // 첫 추정은 대충 (곧 위치 차분으로 수렴)
            SetMode(SpaagMode.Optical, t);
            CombatLog.Post($"<color=#ffaa55>AAA OPTICAL TRACK</color>  {self.Designation}");
        }

        void SetMode(SpaagMode m, Targetable t)
        {
            var prev = Mode;
            Mode = m;
            Target = t;
            if (m == SpaagMode.Search)
            {
                radar.Emitting = true;
                relockLeft = 0f;
                haveSeen = false;
            }
            ApplyGunSettings();
            if (prev != m) ModeChanged?.Invoke(prev, m);
        }

        static bool IsRadarDefeat(RadarLoss r) => r == RadarLoss.Notched || r == RadarLoss.Clutter || r == RadarLoss.Chaff;

        // ─────────────────────────────────────────────
        //  조준 · 사격
        // ─────────────────────────────────────────────

        /// <summary>1차 선형 리드 (표적 가속도 0) — 탄 비행 시간 동안 지금 속도로 직진한다고 봄.</summary>
        public static LeadSolution FirstOrderLead(Vector3 muzzle, Vector3 targetPos, Vector3 targetVel, float muzzleSpeed, float dragK, float gravity)
            => LeadSolver.Solve(muzzle, Vector3.zero, targetPos, targetVel, Vector3.zero, muzzleSpeed, dragK, gravity);

        void AimAndFire(float dt, float range, bool solutionReady)
        {
            Vector3 origin = MuzzleCenter;
            float dist = Vector3.Distance(origin, TrackPosition);
            var lead = FirstOrderLead(origin, TrackPosition, TrackVelocity, muzzleVelocity, bulletDragK, -Physics.gravity.y);
            LastLead = lead;
            if (!lead.valid) return;
            Slew(lead.aimDirection, dt);
            if (!solutionReady || dist > range) return;
            if (Vector3.Angle(mount.forward, lead.aimDirection) > fireConeDeg) return;
            if (coolLeft > 0f) return;
            int n = 0;
            foreach (var g in guns) n += g.Fire(dt);
            Firing = true;
            if (n > 0) lastFire = Time.time;
            burstLeft += dt;
            if (burstLeft >= burstTime)
            {
                burstLeft = 0f;
                coolLeft = burstCooldown;
            }
        }

        Vector3 MuzzleCenter
        {
            get
            {
                if (guns.Count == 0) return mount.position;
                Vector3 c = Vector3.zero;
                foreach (var g in guns) c += g.Muzzle.position;
                return c / guns.Count;
            }
        }

        /// <summary>2축: 포탑 Y 선회 (traverseRate) + 포가 고각 (elevationRate, 최저 · 최고 고각 제한).</summary>
        void Slew(Vector3 worldDir, float dt)
        {
            Vector3 flat = Vector3.ProjectOnPlane(worldDir, Vector3.up);
            if (turret != mount && flat.sqrMagnitude > 1e-6f)
            {
                var want = Quaternion.LookRotation(flat.normalized, Vector3.up);
                turret.rotation = Quaternion.RotateTowards(turret.rotation, want, traverseRateDeg * dt);
                float elev = Mathf.Clamp(Mathf.Asin(Mathf.Clamp(worldDir.y, -1f, 1f)) * Mathf.Rad2Deg, minElevationDeg, maxElevationDeg);
                float cur = -NormalizeDeg(mount.localEulerAngles.x);
                float next = Mathf.MoveTowards(cur, elev, elevationRateDeg * dt);
                mount.localRotation = Quaternion.Euler(-next, 0f, 0f);
            }
            else
            {
                mount.rotation = Quaternion.RotateTowards(mount.rotation, Quaternion.LookRotation(worldDir, Vector3.up), traverseRateDeg * dt);
            }
        }

        static float NormalizeDeg(float a) => a > 180f ? a - 360f : a;

        void OnNearMiss(Vector3 pos, float dist)
        {
            LastNearMissTime = Time.time;
            LastNearMissTarget = Target;
            CombatFx.Explosion(pos, new Color(1f, 0.85f, 0.55f, 0.55f), 1.6f, 0.12f, sound: false);   // 스치는 탄의 섬광 · 충격파 (소리는 near_miss)
            NearMissed?.Invoke(this, Target, pos, dist);
        }

        // ─────────────────────────────────────────────
        //  광학 시야
        // ─────────────────────────────────────────────

        /// <summary>광학으로 보임: opticalRange 안 · 최저 고각 이상 · 지형에 안 가림.</summary>
        public bool OpticalVisible(Targetable t)
        {
            if (!Targetable.Valid(t)) return false;
            Vector3 o = mount.position;
            Vector3 d = t.Position - o;
            float dist = d.magnitude;
            if (dist > opticalRange || dist < 0.1f) return false;
            float el = Mathf.Asin(Mathf.Clamp(d.y / dist, -1f, 1f)) * Mathf.Rad2Deg;
            if (el < minElevationDeg) return false;
            return !Physics.Linecast(o + d / dist * 4f, t.Position, out var hit, MissileController.TerrainMask, QueryTriggerInteraction.Ignore)
                   || hit.collider.GetComponentInParent<Targetable>() == t;
        }

        Targetable ClosestOpposing(float range)
        {
            Targetable best = null;
            float bestD = range;
            foreach (var t in Targetable.All)
            {
                if (!t.IsAlive || t.IsMissile || t.faction == Faction.Enemy) continue;
                float d = Vector3.Distance(transform.position, t.Position);
                if (d < bestD) { bestD = d; best = t; }
            }
            return best;
        }

        public void TakeDamage(float amount, string source)
        {
            if (!IsAlive) return;
            health -= amount;
            if (health > 0f) return;
            CombatLog.Post($"<color=#77ff99>SPAAG DESTROYED</color>  {self.Designation}");
            self.NotifyDestroyed();
            radar.Unlock();
            radar.enabled = false;
            CombatFx.Explosion(transform.position + Vector3.up * 2f, new Color(1f, 0.55f, 0.2f, 0.9f), 11f, 0.7f);
            Destroy(gameObject, 0.1f);
        }

        // ─────────────────────────────────────────────
        //  임시 도형 모양 (외부 에셋 없음 — 에디터 프리팹 빌더도 씀)
        // ─────────────────────────────────────────────

        /// <summary>차체 + 2축 포탑(선회 turret · 고각 mount) + 쌍열 포신 + 레이더 안테나.</summary>
        public void BuildModel(Material mat, Material dark = null)
        {
            if (dark == null) dark = mat != null ? mat : CombatFx.MakeUnlit(new Color(0.23f, 0.24f, 0.21f), false);
            if (mat == null) mat = CombatFx.MakeUnlit(new Color(0.4f, 0.43f, 0.35f), false);
            Part(PrimitiveType.Cube, new Vector3(0f, 1f, 0f), new Vector3(3.2f, 1.3f, 6.4f), mat, transform);           // 차체
            Part(PrimitiveType.Cube, new Vector3(-1.5f, 0.45f, 0f), new Vector3(0.6f, 0.9f, 6.6f), dark, transform);    // 궤도
            Part(PrimitiveType.Cube, new Vector3(1.5f, 0.45f, 0f), new Vector3(0.6f, 0.9f, 6.6f), dark, transform);

            var tu = new GameObject("Turret").transform;
            tu.SetParent(transform, false);
            tu.localPosition = new Vector3(0f, 1.65f, -0.3f);
            Part(PrimitiveType.Cube, new Vector3(0f, 0.55f, 0f), new Vector3(2.6f, 1.1f, 2.8f), mat, tu);
            var mast = Part(PrimitiveType.Cylinder, new Vector3(0f, 1.4f, -1f), new Vector3(0.18f, 0.35f, 0.18f), mat, tu);
            Part(PrimitiveType.Cube, new Vector3(0f, 1.85f, -1f), new Vector3(1.6f, 0.6f, 0.12f), mat, tu);           // 탐색 레이더
            _ = mast;
            Part(PrimitiveType.Sphere, new Vector3(0f, 0.9f, 1.3f), new Vector3(0.7f, 0.7f, 0.7f), dark, tu);         // 추적 레이더 · 광학 조준경

            var mo = new GameObject("Mount").transform;
            mo.SetParent(tu, false);
            mo.localPosition = new Vector3(0f, 0.7f, 0.6f);
            var ms = new List<Transform>();
            foreach (float x in new[] { -1.55f, 1.55f })
            {
                Part(PrimitiveType.Cube, new Vector3(x, 0f, 0.2f), new Vector3(0.5f, 0.6f, 1.2f), mat, mo);            // 포 몸체
                var b = Part(PrimitiveType.Cylinder, new Vector3(x, 0f, 2.1f), new Vector3(0.12f, 1.6f, 0.12f), dark, mo);
                b.localRotation = Quaternion.Euler(90f, 0f, 0f);                                                       // 포신
                var mz = new GameObject("Muzzle").transform;
                mz.SetParent(mo, false);
                mz.localPosition = new Vector3(x, 0f, 3.75f);
                ms.Add(mz);
            }
            turret = tu;
            mount = mo;
            muzzles = ms.ToArray();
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
