using DeltaAux.Flight;
using System;
using System.Collections.Generic;
using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>Lead calculation result.</summary>
    public struct LeadSolution
    {
        public bool valid;
        /// <summary>Where the target will be at that time (where the round meets it).</summary>
        public Vector3 interceptPoint;
        /// <summary>The point to actually aim at (including drop compensation).</summary>
        public Vector3 aimPoint;
        public Vector3 aimDirection;
        /// <summary>Round time of flight (s).</summary>
        public float timeOfFlight;
    }

    /// <summary>
    /// Lead aiming calculation — shared by enemy CIWS · the player HUD aim assist.
    ///   Rounds: inherit the shooter's velocity + muzzle velocity, quadratic drag a = −k·v² (straight-line approximation: s(t) = ln(1 + k·v₀·t)/k → t(s) = (e^{k·s} − 1)/(k·v₀)),
    ///   gravity drop ½·g·t² compensated upward. Target: constant-acceleration prediction p + v·t + ½·a·t². Fixed-point iteration (usually converges in 3–4).
    /// </summary>
    public static class LeadSolver
    {
        public static LeadSolution Solve(Vector3 shooterPos, Vector3 shooterVel, Vector3 targetPos, Vector3 targetVel,
                                         Vector3 targetAccel, float muzzleSpeed, float dragK = 0f, float gravity = 9.81f,
                                         float maxTime = 6f, int iterations = 6)
        {
            var sol = new LeadSolution();
            if (muzzleSpeed <= 1f) return sol;
            Vector3 relV = targetVel - shooterVel;   // rounds inherit the shooter's velocity → solve in relative coordinates
            float t0 = Ballistics.InterceptTime(targetPos - shooterPos, relV, muzzleSpeed);
            float t = t0 > 0f ? t0 : Vector3.Distance(shooterPos, targetPos) / muzzleSpeed;
            Vector3 p = targetPos;
            for (int i = 0; i < iterations; i++)
            {
                p = targetPos + relV * t + 0.5f * targetAccel * t * t;
                float s = Vector3.Distance(shooterPos, p);
                float tn = dragK > 1e-7f
                    ? (Mathf.Exp(Mathf.Min(dragK * s, 30f)) - 1f) / (dragK * muzzleSpeed)
                    : s / muzzleSpeed;
                if (float.IsNaN(tn) || tn > maxTime) return sol;
                if (Mathf.Abs(tn - t) < 1e-4f) { t = tn; break; }
                t = tn;
            }
            p = targetPos + relV * t + 0.5f * targetAccel * t * t;
            sol.timeOfFlight = t;
            sol.interceptPoint = targetPos + targetVel * t + 0.5f * targetAccel * t * t;   // intercept point in world space
            sol.aimPoint = p + Vector3.up * (0.5f * gravity * t * t);                     // relative aim point + drop compensation
            sol.aimDirection = (sol.aimPoint - shooterPos).normalized;
            sol.valid = true;
            return sol;
        }

        /// <summary>Convenience overload for Targetables (the caller estimates and passes the acceleration).</summary>
        public static LeadSolution Solve(Vector3 shooterPos, Vector3 shooterVel, Targetable target, Vector3 targetAccel,
                                         float muzzleSpeed, float dragK = 0f, float gravity = 9.81f)
            => target == null ? default : Solve(shooterPos, shooterVel, target.Position, target.Velocity, targetAccel, muzzleSpeed, dragK, gravity);
    }

    /// <summary>
    /// Raycast ballistic weapon (cannons · CIWS). Rounds are kept in a list without GameObjects; every FixedUpdate
    /// the segment from the previous to the next position (with gravity + quadratic drag) is tested with Linecast (SphereCast if radius > 0) → no high-speed tunneling.
    /// Only tracers (1 in every tracerEvery rounds) are visible; tracer objects come from a pool and follow round positions.
    /// </summary>
    public sealed class BallisticWeapon : MonoBehaviour
    {
        [Header("Gun")]
        public Faction faction = Faction.Enemy;
        [Tooltip("Muzzle (empty = this object, fires along +Z)")]
        public Transform muzzle;
        public float muzzleVelocity = 1100f;
        [Tooltip("Rounds per minute")]
        public float roundsPerMinute = 3000f;
        [Tooltip("Dispersion (MOA, 1 MOA ≈ 0.29 mrad)")]
        public float dispersionMoa = 6f;
        public float damage = 2f;
        public float lifetime = 4f;
        [Tooltip("Round hit radius (m, 0 = Linecast)")]
        public float hitRadius = 0f;

        [Header("Ballistics")]
        public bool gravity = true;
        [Tooltip("Quadratic drag coefficient k (1/m) — a = −k·v²")]
        public float dragK = 0.00045f;
        [Tooltip("Hit layers (empty = faction default + terrain)")]
        public LayerMask hitMask;

        [Header("Tracers")]
        [Tooltip("One tracer every this many rounds (1 = all)")]
        public int tracerEvery = 3;
        public Color tracerColor = new Color(1f, 0.55f, 0.25f, 1f);
        public float tracerLength = 12f, tracerWidth = 0.25f;
        public int tracerPoolSize = 64;

        [Header("Near miss (optional)")]
        [Tooltip("NearMiss for every round passing within this distance (m) of nearMissTarget (0 = off) — AA gun shock waves · near tracer effects")]
        public float nearMissRadius = 0f;
        [Tooltip("Near-miss target (usually the target the gunner is aiming at)")]
        public Targetable nearMissTarget;

        public event Action<IDamageable> Hit;
        /// <summary>A round passed within nearMissRadius of nearMissTarget without hitting it (closest point, distance m). Once per round.</summary>
        public event Action<Vector3, float> NearMiss;
        /// <summary>Any cannon fired this step (weapon, rounds) — for firing sounds.</summary>
        public static event Action<BallisticWeapon, int> AnyFired;

        struct Round
        {
            public Vector3 pos, vel;
            public float life;
            public int tracer;   // tracer pool index, -1 = none
            public bool near;    // NearMiss already sent
        }

        readonly List<Round> rounds = new List<Round>(256);
        readonly List<Transform> tracerPool = new List<Transform>();
        readonly Stack<int> freeTracers = new Stack<int>();
        Rigidbody body;
        Vector3 lastPos, ownVel;
        bool havePos;
        float cooldown;
        int shotCount;
        System.Random rng = new System.Random();

        public int RoundsInFlight => rounds.Count;
        public int TracersActive => tracerPool.Count - freeTracers.Count;
        public Transform Muzzle => muzzle != null ? muzzle : transform;
        public Vector3 OwnVelocity => body != null ? body.linearVelocity : ownVel;

        int Mask
        {
            get
            {
                if (hitMask.value != 0) return hitMask.value;
                return (faction == Faction.Player ? CombatLayers.PlayerShotMask : CombatLayers.EnemyShotMask) | MissileController.TerrainMask;
            }
        }

        void Awake() => body = GetComponentInParent<Rigidbody>();
        void OnEnable() => FloatingOrigin.Shifted += OnOriginShift;
        void OnDisable() => FloatingOrigin.Shifted -= OnOriginShift;

        void OnOriginShift(Vector3 delta)
        {
            lastPos += delta;
            for (int i = 0; i < rounds.Count; i++)
            {
                var r = rounds[i];
                r.pos += delta;
                rounds[i] = r;
            }
        }

        /// <summary>Fires if allowed this physics step (rate-of-fire limit). Returns rounds fired.</summary>
        public int Fire(float dt)
        {
            cooldown = Mathf.Max(cooldown - dt, -dt);   // do not accumulate while not firing
            int n = 0;
            float interval = 60f / Mathf.Max(roundsPerMinute, 1f);
            while (cooldown <= 0f)
            {
                FireOne(Muzzle.position, Muzzle.forward);
                cooldown += interval;
                n++;
            }
            if (n > 0) AnyFired?.Invoke(this, n);
            return n;
        }

        /// <summary>One round (dispersion applied).</summary>
        public void FireOne(Vector3 origin, Vector3 dir)
        {
            float sigma = dispersionMoa * 0.000290888f;   // MOA → rad
            Vector3 jitter = new Vector3(Gauss() * sigma, Gauss() * sigma, 0f);
            Quaternion q = Quaternion.LookRotation(dir);
            Vector3 d = (q * new Vector3(jitter.x, jitter.y, 1f)).normalized;
            int tr = -1;
            if (tracerEvery > 0 && shotCount++ % tracerEvery == 0) tr = TakeTracer();
            rounds.Add(new Round { pos = origin, vel = OwnVelocity + d * muzzleVelocity, life = lifetime, tracer = tr });
        }

        float Gauss()
        {
            double u1 = 1.0 - rng.NextDouble(), u2 = rng.NextDouble();
            return (float)(Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2));
        }

        void FixedUpdate()
        {
            float dt = Time.fixedDeltaTime;
            if (havePos) ownVel = (transform.position - lastPos) / Mathf.Max(dt, 1e-4f);
            lastPos = transform.position;
            havePos = true;
            Step(dt);
        }

        /// <summary>Advances all rounds one step (can be called directly from tests).</summary>
        public void Step(float dt)
        {
            int mask = Mask;
            Vector3 g = gravity ? Physics.gravity : Vector3.zero;
            for (int i = rounds.Count - 1; i >= 0; i--)
            {
                var r = rounds[i];
                r.life -= dt;
                if (r.life <= 0f) { Remove(i, r); continue; }
                // semi-implicit integration: move with the end-of-step velocity (gravity + quadratic drag)
                float sp = r.vel.magnitude;
                Vector3 a = g - r.vel * (dragK * sp);
                Vector3 nextVel = r.vel + a * dt;
                Vector3 next = r.pos + (r.vel + nextVel) * 0.5f * dt;
                Vector3 seg = next - r.pos;
                float len = seg.magnitude;
                bool hit;
                RaycastHit h;
                if (hitRadius > 0f) hit = Physics.SphereCast(r.pos, hitRadius, seg / Mathf.Max(len, 1e-5f), out h, len, mask, QueryTriggerInteraction.Ignore);
                else hit = Physics.Linecast(r.pos, next, out h, mask, QueryTriggerInteraction.Ignore);
                if (hit)
                {
                    var d = h.collider.GetComponentInParent<IDamageable>();
                    if (d != null && d.Faction != faction && d.IsAlive)
                    {
                        d.TakeDamage(damage, "bullet");
                        Hit?.Invoke(d);
                    }
                    else
                    {
                        var sd = h.collider.GetComponentInParent<IShootDown>();
                        var mb = sd as MissileBase;
                        if (sd != null && (mb == null || mb.faction != faction)) sd.ShootDown();
                    }
                    Remove(i, r);
                    continue;
                }
                if (nearMissRadius > 0f && !r.near && nearMissTarget != null && nearMissTarget.IsAlive
                    && NearestOnSegment(r.pos, next, nearMissTarget.Position, out var np, out float nd) && nd <= nearMissRadius)
                {
                    r.near = true;
                    NearMiss?.Invoke(np, nd);
                }
                r.pos = next;
                r.vel = nextVel;
                rounds[i] = r;
            }
        }

        /// <summary>Closest point to p on segment a→b — true only if it lies inside the segment (not at an end), so a pass is caught only once.</summary>
        static bool NearestOnSegment(Vector3 a, Vector3 b, Vector3 p, out Vector3 nearest, out float dist)
        {
            Vector3 ab = b - a;
            float len2 = ab.sqrMagnitude;
            float t = len2 > 1e-8f ? Vector3.Dot(p - a, ab) / len2 : 0f;
            nearest = a + ab * Mathf.Clamp01(t);
            dist = Vector3.Distance(nearest, p);
            return t > 0f && t <= 1f;
        }

        void Remove(int i, in Round r)
        {
            if (r.tracer >= 0) ReturnTracer(r.tracer);
            rounds.RemoveAt(i);
        }

        void LateUpdate()
        {
            // tracers: interpolated between physics steps to match round positions
            float lead = Time.time - Time.fixedTime;
            for (int i = 0; i < rounds.Count; i++)
            {
                var r = rounds[i];
                if (r.tracer < 0) continue;
                var t = tracerPool[r.tracer];
                float sp = r.vel.magnitude;
                if (sp < 1f) continue;
                Vector3 dir = r.vel / sp;
                float len = Mathf.Min(tracerLength, sp * 0.02f);
                t.SetPositionAndRotation(r.pos + r.vel * lead - dir * len * 0.5f, Quaternion.LookRotation(dir));
                t.localScale = new Vector3(tracerWidth, tracerWidth, len);
            }
        }

        int TakeTracer()
        {
            if (freeTracers.Count == 0)
            {
                if (tracerPool.Count >= tracerPoolSize) return -1;   // pool full → this round is invisible
                var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
                if (Application.isPlaying) DestroyImmediate(go.GetComponent<Collider>());
                go.name = "Tracer";
                go.transform.SetParent(null, false);
                var mr = go.GetComponent<MeshRenderer>();
                mr.sharedMaterial = FxMaterials.Glow;
                mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                mr.receiveShadows = false;
                var mpb = new MaterialPropertyBlock();
                mpb.SetColor("_BaseColor", tracerColor);
                mr.SetPropertyBlock(mpb);
                go.SetActive(false);
                tracerPool.Add(go.transform);
                freeTracers.Push(tracerPool.Count - 1);
            }
            int k = freeTracers.Pop();
            tracerPool[k].gameObject.SetActive(true);
            return k;
        }

        void ReturnTracer(int k)
        {
            if (k < 0 || k >= tracerPool.Count) return;
            tracerPool[k].gameObject.SetActive(false);
            freeTracers.Push(k);
        }

        void OnDestroy()
        {
            foreach (var t in tracerPool) if (t != null) Destroy(t.gameObject);
        }

        /// <summary>Point to aim at to hit the target with this weapon.</summary>
        public LeadSolution Lead(Targetable t, Vector3 targetAccel = default)
            => LeadSolver.Solve(Muzzle.position, OwnVelocity, t, targetAccel, muzzleVelocity, dragK, gravity ? -Physics.gravity.y : 0f);
    }
}
