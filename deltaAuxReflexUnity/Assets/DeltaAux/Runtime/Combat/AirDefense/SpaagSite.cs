using System;
using System.Collections.Generic;
using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>SPAAG fire control state.</summary>
    public enum SpaagMode
    {
        /// <summary>Searching for a target with the search radar (radar emitting — RWR "AAA" search).</summary>
        Search,
        /// <summary>Radar lock · radar-aimed fire (RWR "AAA" lock).</summary>
        Radar,
        /// <summary>Radar broken by notch · clutter · chaff, switched to optical aiming — radar silent, no RWR warning, range · accuracy ↓.</summary>
        Optical,
    }

    /// <summary>
    /// Self-propelled anti-aircraft gun (SPAAG). Menu DeltaAux → Place Enemy → SPAAG.
    ///   Radar mode: fire control radar (RadarSensor) STT lock → first-order linear lead from tracked position · velocity (LeadSolver, accel 0) → twin-gun bursts.
    ///   Optical mode: when notch · clutter · chaff breaks the radar lock, the radar goes off (emission stops → no RWR warning) and tracking is optical.
    ///             Range shrinks to opticalRange, velocity is estimated late from position differences + dispersion ↑ → accuracy slightly ↓.
    ///   Rounds: two BallisticWeapon guns (900~1100 m/s, tracer · near-miss events). Not fooled by chaff · flares —
    ///       to avoid them, jink laterally (change position during the round flight time) or use terrain masking.
    ///   ThreatManager reads radar lock · fire as AAA_Radar and optical fire (after seeing near-miss rounds) as AAA_Optical.
    /// Destructible by player weapons (Targetable Launcher · Enemy layer).
    /// </summary>
    public sealed class SpaagSite : MonoBehaviour, IDamageable
    {
        [Header("Engagement")]
        [Tooltip("Radar mode engagement (firing) range (m)")]
        public float engagementRange = 2000f;
        [Tooltip("Search radar range (m) — inside this it shows as search on RWR and tries to lock, fires only within engagementRange")]
        public float radarSearchRange = 4000f;
        [Tooltip("Optical mode engagement range (m)")]
        public float opticalRange = 1200f;
        [Tooltip("Barrel min · max elevation (°)")]
        public float minElevationDeg = -3f, maxElevationDeg = 85f;
        [Tooltip("Turret traverse rate (°/s)")]
        public float traverseRateDeg = 80f;
        [Tooltip("Barrel elevation rate (°/s)")]
        public float elevationRateDeg = 60f;
        [Tooltip("Fire when the aiming error is within this angle (°)")]
        public float fireConeDeg = 2f;

        [Header("Gun (twin)")]
        [Range(900f, 1100f)] public float muzzleVelocity = 1000f;
        [Tooltip("Rounds per minute per barrel")]
        public float roundsPerMinutePerBarrel = 900f;
        [Tooltip("Burst duration (s)")]
        public float burstTime = 1.2f;
        [Tooltip("Cooldown after a burst (s)")]
        public float burstCooldown = 1.5f;
        public float damage = 3f;
        [Tooltip("Radar mode dispersion (MOA)")]
        public float dispersionMoa = 4f;
        [Tooltip("Round drag coefficient k (1/m)")]
        public float bulletDragK = 0.00035f;
        public float roundLifetime = 4.5f;
        [Tooltip("Tracer interval (rounds)")]
        public int tracerEvery = 2;
        public Color tracerColor = new Color(1f, 0.82f, 0.3f, 1f);
        public float tracerLength = 22f, tracerWidth = 0.5f;
        [Tooltip("A near miss when a round passes within this distance (m) of the target (shockwave · flash)")]
        public float nearMissRadius = 30f;

        [Header("Radar (fire control)")]
        [Tooltip("Doppler notch — the radar loses the target when line-of-sight speed is below this (m/s)")]
        public float radarNotchSpeed = 30f;
        [Tooltip("Interval for retrying after losing the lock (s)")]
        public float relockInterval = 0.5f;
        [Tooltip("Time from lock to firing solution (s)")]
        public float radarSettleTime = 0.5f;

        [Header("Optical backup")]
        public bool opticalBackup = true;
        [Tooltip("Time from switching to optical until the first shot (s)")]
        public float opticalAcquireTime = 0.8f;
        [Tooltip("Optical mode dispersion multiplier")]
        public float opticalDispersionMultiplier = 1.8f;
        [Tooltip("Optical tracking velocity estimate smoothing (smaller = follows later → lead error while maneuvering)")]
        [Range(0.02f, 1f)] public float opticalVelocitySmoothing = 0.12f;
        [Tooltip("Radar re-lock attempt interval during optical mode (s)")]
        public float radarRetryInterval = 3f;

        [Header("Hull")]
        public float maxHealth = 25f;
        public bool buildModel = true;
        [Tooltip("Traversing turret (Y axis) — filled by BuildModel")]
        public Transform turret;
        [Tooltip("Gun mount (local X axis elevation) — filled by BuildModel")]
        public Transform mount;
        [Tooltip("Muzzles (mount children) — filled by BuildModel")]
        public Transform[] muzzles;

        static readonly List<SpaagSite> active = new List<SpaagSite>();
        public static IReadOnlyList<SpaagSite> Active => active;
        /// <summary>Near-miss round (shooter, target, position, distance m) — cockpit audio · effects.</summary>
        public static event Action<SpaagSite, Targetable, Vector3, float> NearMissed;

        public event Action<SpaagMode, SpaagMode> ModeChanged;

        public Faction Faction => Faction.Enemy;
        public bool IsAlive => health > 0f;
        public SpaagMode Mode { get; private set; } = SpaagMode.Search;
        public Targetable Target { get; private set; }
        public RadarSensor Radar => radar;
        public IReadOnlyList<BallisticWeapon> Guns => guns;
        public LeadSolution LastLead { get; private set; }
        /// <summary>Target position · velocity currently used for the lead (radar track or optical estimate).</summary>
        public Vector3 TrackPosition { get; private set; }
        public Vector3 TrackVelocity { get; private set; }
        public bool Firing { get; private set; }
        public bool InBurstCooldown => coolLeft > 0f;
        /// <summary>Time of the last near miss (Time.time, -∞ if none).</summary>
        public float LastNearMissTime { get; private set; } = float.NegativeInfinity;
        public Targetable LastNearMissTarget { get; private set; }
        /// <summary>Current range (per mode).</summary>
        public float CurrentRange => Mode == SpaagMode.Optical ? opticalRange : engagementRange;

        /// <summary>Fired at t within the last 0.6 s.</summary>
        public bool IsEngaging(Targetable t) => t != null && Target == t && Time.time - lastFire < 0.6f;
        /// <summary>The fire control radar has t locked and is emitting (RWR "AAA").</summary>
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

        /// <summary>Inspector values → guns (including the optical mode dispersion multiplier).</summary>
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
        //  Per mode
        // ─────────────────────────────────────────────

        void UpdateSearch(float dt)
        {
            radar.Emitting = true;
            if (turret != transform) turret.Rotate(0f, 30f * dt, 0f, Space.World);   // slowly scans around while searching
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
            // not seen by radar: if due to notch · clutter and visible optically, switch to optical fire immediately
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
                    EnterOptical(lost);   // AAA isn't fooled by chaff · notching — keeps going by eye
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
            // optical tracking: position is visible but velocity is estimated late by smoothing position differences → lead lags during hard maneuvers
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
                radar.Emitting = true;   // brief emission to try a re-lock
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
            radar.Emitting = false;   // radar silent → no RWR warning
            opticalHeld = 0f;
            retryLeft = radarRetryInterval;
            haveSeen = true;
            lastSeenPos = t.Position;
            TrackPosition = t.Position;
            TrackVelocity = t.Velocity * 0.5f;   // rough first estimate (soon converges via position differences)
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
        //  Aiming · firing
        // ─────────────────────────────────────────────

        /// <summary>First-order linear lead (target accel 0) — assumes it flies straight at the current velocity during the round flight time.</summary>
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

        /// <summary>2 axes: turret Y traverse (traverseRate) + mount elevation (elevationRate, limited to min · max elevation).</summary>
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
            CombatFx.Explosion(pos, new Color(1f, 0.85f, 0.55f, 0.55f), 1.6f, 0.12f, sound: false);   // flash · shockwave of a passing round (sound is near_miss)
            NearMissed?.Invoke(this, Target, pos, dist);
        }

        // ─────────────────────────────────────────────
        //  Optical sight
        // ─────────────────────────────────────────────

        /// <summary>Optically visible: within opticalRange · above min elevation · not masked by terrain.</summary>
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
        //  Placeholder primitive model (no external assets — also used by the editor prefab builder)
        // ─────────────────────────────────────────────

        /// <summary>Hull + 2-axis turret (traverse turret · elevation mount) + twin barrels + radar antennas.</summary>
        public void BuildModel(Material mat, Material dark = null)
        {
            if (dark == null) dark = mat != null ? mat : CombatFx.MakeUnlit(new Color(0.23f, 0.24f, 0.21f), false);
            if (mat == null) mat = CombatFx.MakeUnlit(new Color(0.4f, 0.43f, 0.35f), false);
            Part(PrimitiveType.Cube, new Vector3(0f, 1f, 0f), new Vector3(3.2f, 1.3f, 6.4f), mat, transform);           // hull
            Part(PrimitiveType.Cube, new Vector3(-1.5f, 0.45f, 0f), new Vector3(0.6f, 0.9f, 6.6f), dark, transform);    // tracks
            Part(PrimitiveType.Cube, new Vector3(1.5f, 0.45f, 0f), new Vector3(0.6f, 0.9f, 6.6f), dark, transform);

            var tu = new GameObject("Turret").transform;
            tu.SetParent(transform, false);
            tu.localPosition = new Vector3(0f, 1.65f, -0.3f);
            Part(PrimitiveType.Cube, new Vector3(0f, 0.55f, 0f), new Vector3(2.6f, 1.1f, 2.8f), mat, tu);
            var mast = Part(PrimitiveType.Cylinder, new Vector3(0f, 1.4f, -1f), new Vector3(0.18f, 0.35f, 0.18f), mat, tu);
            Part(PrimitiveType.Cube, new Vector3(0f, 1.85f, -1f), new Vector3(1.6f, 0.6f, 0.12f), mat, tu);           // search radar
            _ = mast;
            Part(PrimitiveType.Sphere, new Vector3(0f, 0.9f, 1.3f), new Vector3(0.7f, 0.7f, 0.7f), dark, tu);         // tracking radar · optical sight

            var mo = new GameObject("Mount").transform;
            mo.SetParent(tu, false);
            mo.localPosition = new Vector3(0f, 0.7f, 0.6f);
            var ms = new List<Transform>();
            foreach (float x in new[] { -1.55f, 1.55f })
            {
                Part(PrimitiveType.Cube, new Vector3(x, 0f, 0.2f), new Vector3(0.5f, 0.6f, 1.2f), mat, mo);            // gun body
                var b = Part(PrimitiveType.Cylinder, new Vector3(x, 0f, 2.1f), new Vector3(0.12f, 1.6f, 0.12f), dark, mo);
                b.localRotation = Quaternion.Euler(90f, 0f, 0f);                                                       // barrel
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
