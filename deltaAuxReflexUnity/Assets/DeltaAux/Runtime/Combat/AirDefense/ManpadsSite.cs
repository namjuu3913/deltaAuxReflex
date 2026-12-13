using System;
using System.Collections.Generic;
using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>
    /// Man-portable air defense (MANPADS) gunner — a small ground unit. Menu DeltaAux → Place Enemy → MANPADS.
    ///   Passive infrared: no radar → no RWR warning at all before launch.
    ///   Conditions: line of sight (not masked by terrain) · distance ≤ engagementRange · altitude (above the gunner) ≤ altitudeCeiling · enough heat signal (by seeker irLockRange)
    ///         → fires once these hold for lockTime (1.5 s). When a condition breaks, lock progress decays at the lockDecay rate.
    ///   Missile: MissileController + MissileData.CreateManpads() (short strong boost · high G · thick white smoke, IR seeker → decoyed by flares).
    ///   After launch, while the motor burns, the ship's IRST (RWR integrated) sees the plume and ThreatManager warns MANPADS_IR.
    /// Destructible by player weapons (Targetable Launcher · Enemy layer).
    /// </summary>
    public sealed class ManpadsSite : MonoBehaviour, IDamageable
    {
        [Header("Engagement")]
        [Tooltip("Engagement range (m)")]
        public float engagementRange = 3000f;
        [Tooltip("Up to targets this much (m) higher than the gunner — above that, the missile lacks energy")]
        public float altitudeCeiling = 2500f;
        [Tooltip("Does not fire closer than this (m) — not enough fuze · launch safety distance")]
        public float minRange = 300f;
        [Tooltip("Infrared lock hold time (s) — fires when full")]
        public float lockTime = 1.5f;
        [Tooltip("Lock progress decay rate when a condition breaks (× time)")]
        public float lockDecay = 2f;
        [Tooltip("Heat signal threshold (1 = seeker limit). Higher means the target must be closer or hotter to lock")]
        public float heatThreshold = 1.1f;
        [Tooltip("Search interval (s)")]
        public float scanInterval = 0.25f;

        [Header("Missile")]
        [Tooltip("Leave empty for the code default MANPADS (MissileData.CreateManpads)")]
        public MissileData missile;
        public int missilesLeft = 3;
        [Tooltip("Reload (s)")]
        public float reloadTime = 10f;
        [Tooltip("Extra launch elevation (°) — slightly above the target direction (compensates initial drop)")]
        public float launchLoftDeg = 4f;
        [Tooltip("Launch position (local, gunner's shoulder)")]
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
        /// <summary>Infrared lock progress (s; fires when it reaches lockTime).</summary>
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

        /// <summary>Whether an infrared lock is possible on this target now (line of sight · distance · altitude · heat).</summary>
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

        /// <summary>Heat signal relative to the seeker (1 = limit) — same formula as MissileController.IrIntensity (heat ÷ (distance/irLockRange)²).</summary>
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

        /// <summary>One shot at the current target (or the nearest opposing craft) ignoring conditions — for the test trigger.</summary>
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

        /// <summary>Placeholder shapes: gunner + launch tube + sandbags (also used by the editor prefab builder).</summary>
        public void BuildModel(Material mat, Material dark = null)
        {
            if (dark == null) dark = mat != null ? mat : CombatFx.MakeUnlit(new Color(0.23f, 0.24f, 0.21f), false);
            if (mat == null) mat = CombatFx.MakeUnlit(new Color(0.38f, 0.42f, 0.32f), false);
            Part(PrimitiveType.Capsule, new Vector3(0f, 0.9f, 0f), new Vector3(0.55f, 0.9f, 0.55f), mat, transform);       // gunner
            var tube = Part(PrimitiveType.Cylinder, new Vector3(0.3f, 1.6f, 0.2f), new Vector3(0.12f, 0.8f, 0.12f), dark, transform);
            tube.localRotation = Quaternion.Euler(70f, 0f, 0f);                                                             // launch tube
            Part(PrimitiveType.Cube, new Vector3(0f, 0.3f, 0.9f), new Vector3(1.6f, 0.6f, 0.4f), dark, transform);          // cover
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
