using System;
using System.Collections.Generic;
using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>
    /// SAM site (for testing — works on its own when placed in a scene). Menu DeltaAux → Place Enemy → SAM Site.
    ///   Search radar (all-around) finds opposing craft and goes to STT lock → fires a large SAM once the lock holds for lockTimeBeforeLaunch.
    ///   The SAM is command guided (tracks this radar's point to the end) → evade by low canyon flight (terrain masking · clutter) · beaming (notch) · chaff.
    ///   Optional: close-in CIWS (ciws = true).
    /// Destructible by player weapons (Targetable Launcher · Enemy layer).
    /// </summary>
    public sealed class SamSite : MonoBehaviour, IDamageable
    {
        [Header("Missile")]
        [Tooltip("Leave empty for the code default large SAM (MissileData.CreateHeavySam)")]
        public MissileData missile;
        public int missilesLeft = 8;
        public int maxInFlight = 2;
        public float launchInterval = 8f;
        [Tooltip("Lock must be held this long (s) before launch")]
        public float lockTimeBeforeLaunch = 3f;
        public float minLaunchRange = 1500f;
        public float maxLaunchRange = 18000f;
        [Tooltip("Launch angle (° up) — the large SAM is lofted high and then turns")]
        public float launchElevationDeg = 55f;
        [Tooltip("Launcher position (local)")]
        public Vector3 launchPoint = new Vector3(0f, 4f, 0f);

        [Header("Radar")]
        [Tooltip("Radar detection range (m, for RCS 5 m²) — applied as-is to the radar (RadarSensor.maxRange) at start")]
        public float radarRange = 18000f;
        [Tooltip("Retry interval after losing the lock (s)")]
        public float relockInterval = 1f;

        [Header("Hull")]
        public float maxHealth = 30f;
        public bool ciws = true;
        public bool buildModel = true;
        [Tooltip("Rotating radar antenna shape (filled by BuildModel)")]
        public Transform dish;

        public Faction Faction => Faction.Enemy;
        public bool IsAlive => health > 0f;
        public RadarSensor Radar => radar;
        public float LockHeld { get; private set; }
        public IReadOnlyList<MissileController> InFlight => inFlight;
        /// <summary>Last reason a lock could not be made (judged relative to the player on search failure — for diagnostics).</summary>
        public RadarLoss LastReason { get; private set; } = RadarLoss.None;
        /// <summary>Diagnostics: distance to the player at the last check (m).</summary>
        public float LastTargetDistance { get; private set; }

        /// <summary>One-line status (for the test overlay).</summary>
        public string Status
        {
            get
            {
                if (!IsAlive) return "DESTROYED";
                string ammo = $"{missilesLeft} left, {inFlight.Count} in flight";
                if (!radar.IsTracking)
                    return $"SEARCH  no lock: {LastReason}  ({LastTargetDistance / 1000f:0.0} km)  [{ammo}]";
                float d = Vector3.Distance(transform.position, radar.TrackPosition);
                string why = d < minLaunchRange ? "too close" : d > maxLaunchRange ? "too far"
                           : LockHeld < lockTimeBeforeLaunch ? $"locking {LockHeld:0.0}/{lockTimeBeforeLaunch:0}s"
                           : missilesLeft <= 0 ? "empty" : inFlight.Count >= maxInFlight ? "max in flight"
                           : cooldown > 0f ? $"reload {cooldown:0.0}s" : "launch";
                return $"LOCK {(radar.LockedTarget != null ? radar.LockedTarget.Designation : "CHAFF")}  {d / 1000f:0.0} km  {why}  [{ammo}]";
            }
        }

        public event Action<MissileController> MissileLaunched;

        RadarSensor radar;
        float health, cooldown, relockLeft;
        readonly List<MissileController> inFlight = new List<MissileController>();
        Targetable self;

        void Awake()
        {
            health = maxHealth;
            if (missile == null) missile = MissileData.CreateHeavySam();
            int el = LayerMask.NameToLayer(CombatLayers.Enemy);
            if (el >= 0) gameObject.layer = el;
            if (buildModel && GetComponentInChildren<Renderer>() == null) BuildModel(null);
            if (GetComponent<Collider>() == null)
            {
                var bc = gameObject.AddComponent<BoxCollider>();
                bc.center = new Vector3(0f, 2f, 0f);
                bc.size = new Vector3(8f, 4f, 8f);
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
                var rg = new GameObject("Radar");
                rg.transform.SetParent(transform, false);
                rg.transform.localPosition = new Vector3(0f, 6f, 0f);
                radar = rg.AddComponent<RadarSensor>();
                radar.maxRange = radarRange;
                radar.azimuthHalfDeg = 180f;
                radar.elevationHalfDeg = 88f;
                radar.notchSpeed = 35f;
                radar.searchInterval = 1f;
            }
            radar.faction = Faction.Enemy;
            radar.maxRange = radarRange;   // radarRange takes precedence over radar values saved in the prefab · scene
            if (ciws && GetComponentInChildren<CiwsTurret>() == null)
            {
                var cg = new GameObject("CIWS");
                cg.transform.SetParent(transform, false);
                cg.transform.localPosition = new Vector3(3f, 3.5f, -3f);
                var gun = cg.AddComponent<BallisticWeapon>();
                gun.faction = Faction.Enemy;
                var turret = cg.AddComponent<CiwsTurret>();
                turret.gun = gun;
                if (buildModel) BuildTurretModel(cg.transform, null);
            }
            cooldown = 2f;
        }

        void FixedUpdate()
        {
            if (!IsAlive) return;
            float dt = Time.fixedDeltaTime;
            if (dish != null) dish.Rotate(0f, (radar.IsTracking ? 0f : 60f) * dt, 0f, Space.World);
            inFlight.RemoveAll(m => m == null || m.Done);
            cooldown -= dt;

            if (!radar.IsTracking)
            {
                LockHeld = 0f;
                relockLeft -= dt;
                if (relockLeft <= 0f)
                {
                    relockLeft = relockInterval;
                    var t = PickTarget();
                    if (t != null && radar.Lock(t))
                    {
                        LastReason = RadarLoss.None;
                        CombatLog.Post($"<color=#ff7755>SAM RADAR LOCK</color>  {self.Designation}");
                    }
                    else if (t != null) LastReason = radar.LastLoss;
                }
                return;
            }
            if (dish != null) dish.rotation = Quaternion.LookRotation(Flat(radar.TrackPosition - dish.position), Vector3.up);
            LockHeld += dt;
            if (radar.LockedTarget == null) return;   // do not fire again while tracking chaff
            float d = Vector3.Distance(transform.position, radar.TrackPosition);
            if (LockHeld >= lockTimeBeforeLaunch && cooldown <= 0f && missilesLeft > 0 && inFlight.Count < maxInFlight
                && d >= minLaunchRange && d <= maxLaunchRange)
                Launch();
        }

        static Vector3 Flat(Vector3 v) { v.y = 0f; return v.sqrMagnitude > 1e-4f ? v : Vector3.forward; }

        Targetable PickTarget()
        {
            Targetable best = null;
            float bestD = float.MaxValue;
            radar.Scan();
            foreach (var t in radar.Contacts)
            {
                if (t.IsMissile || t.faction == Faction.Enemy) continue;
                float d = Vector3.Distance(transform.position, t.Position);
                if (d < bestD) { bestD = d; best = t; }
            }
            // diagnostics: if nothing was found, record why the player is not seen
            var p = best != null ? best : FindPlayer();
            if (p != null)
            {
                LastTargetDistance = Vector3.Distance(transform.position, p.Position);
                if (best == null) LastReason = radar.Evaluate(p).reason;
            }
            return best;
        }

        static Targetable FindPlayer()
        {
            foreach (var c in Targetable.All) if (c.kind == ContactKind.Player && c.IsAlive) return c;
            return null;
        }

        /// <summary>One shot at the currently locked target (ignores conditions — for the test trigger). Without a lock, first locks the nearest opposing craft.</summary>
        public MissileController ForceLaunch()
        {
            if (!IsAlive || missilesLeft <= 0) return null;
            if (!radar.IsTracking)
            {
                var t = PickTarget();
                if (t == null) t = FindPlayer();
                if (t == null) return null;
                radar.Lock(t);   // fire even if the lock fails (memory guidance, then lost)
                if (!radar.IsTracking) return LaunchAt(t);
            }
            return Launch();
        }

        MissileController Launch() => LaunchAt(radar.LockedTarget);

        MissileController LaunchAt(Targetable target)
        {
            if (target == null) return null;
            Vector3 pos = transform.TransformPoint(launchPoint);
            Vector3 h = Flat(target.Position - pos).normalized;
            float e = launchElevationDeg * Mathf.Deg2Rad;
            Vector3 dir = h * Mathf.Cos(e) + Vector3.up * Mathf.Sin(e);
            var m = MissileController.Launch(missile, Faction.Enemy, pos, Quaternion.LookRotation(dir), Vector3.zero, target, radar);
            missilesLeft--;
            cooldown = launchInterval;
            inFlight.Add(m);
            MissileLaunched?.Invoke(m);
            CombatLog.Post($"<color=#ff4433>SAM LAUNCH</color>  {missile.displayName}  {Vector3.Distance(pos, target.Position) / 1000f:0.0} km");
            return m;
        }

        public void TakeDamage(float amount, string source)
        {
            if (!IsAlive) return;
            health -= amount;
            if (health > 0f) return;
            CombatLog.Post($"<color=#77ff99>SAM SITE DESTROYED</color>  {self.Designation}");
            self.NotifyDestroyed();
            radar.Unlock();
            radar.enabled = false;
            foreach (var c in GetComponentsInChildren<CiwsTurret>()) c.enabled = false;
            CombatFx.Explosion(transform.position + Vector3.up * 3f, new Color(1f, 0.55f, 0.2f, 0.9f), 14f, 0.8f);
            Destroy(gameObject, 0.1f);
        }

        // ─────────────────────────────────────────────
        //  Simple shape (no external assets)
        // ─────────────────────────────────────────────

        /// <summary>Placeholder shape (also used by the editor prefab builder — mat = material asset, null = built in code).</summary>
        public void BuildModel(Material mat)
        {
            if (mat == null) mat = CombatFx.MakeUnlit(new Color(0.42f, 0.44f, 0.38f), false);
            Part(PrimitiveType.Cube, new Vector3(0f, 1f, 0f), new Vector3(7f, 2f, 7f), mat, transform);
            var launcher = Part(PrimitiveType.Cube, new Vector3(0f, 3.5f, 1.5f), new Vector3(3f, 1.6f, 6f), mat, transform);
            launcher.localRotation = Quaternion.Euler(-35f, 0f, 0f);
            var mast = Part(PrimitiveType.Cylinder, new Vector3(-2.5f, 4f, -2.5f), new Vector3(0.4f, 2f, 0.4f), mat, transform);
            var d = new GameObject("Dish").transform;
            d.SetParent(transform, false);
            d.localPosition = new Vector3(-2.5f, 6.3f, -2.5f);
            Part(PrimitiveType.Cube, new Vector3(0f, 0f, 0.3f), new Vector3(3.2f, 1.6f, 0.15f), mat, d);
            dish = d;
            _ = mast;
        }

        public static void BuildTurretModel(Transform t, Material mat)
        {
            if (mat == null) mat = CombatFx.MakeUnlit(new Color(0.5f, 0.5f, 0.48f), false);
            Part(PrimitiveType.Cube, Vector3.zero, new Vector3(1.2f, 1.2f, 1.2f), mat, t);
            Part(PrimitiveType.Cylinder, new Vector3(0f, 0f, 1.2f), new Vector3(0.15f, 0.9f, 0.15f), mat, t).localRotation = Quaternion.Euler(90f, 0f, 0f);
        }

        static Transform Part(PrimitiveType type, Vector3 pos, Vector3 scale, Material mat, Transform parent)
        {
            var go = GameObject.CreatePrimitive(type);
            var c = go.GetComponent<Collider>();
            if (Application.isPlaying) Destroy(c); else DestroyImmediate(c);
            go.transform.SetParent(parent, false);
            go.transform.localPosition = pos;
            go.transform.localScale = scale;
            var r = go.GetComponent<MeshRenderer>();
            r.sharedMaterial = mat;
            return go.transform;
        }
    }
}
