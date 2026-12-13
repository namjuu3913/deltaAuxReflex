using System;
using System.Collections.Generic;
using DeltaAux.Flight;
using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>
    /// RWR / threat data hub attached to a ship. Every physics step it gathers the radar locks · missiles · CIWS fire aimed at me
    /// and keeps them as List&lt;ThreatInfo&gt; — FBW auto-evasion · AI tactical decisions (OpenDecider) · RWR/HUD only need to read this.
    ///
    ///   Sensor simulation (simulateSensors, on by default):
    ///     RWR  — detects radar emissions only: radars with an STT lock on me, ARH seekers after Pitbull, SAM sites command-guiding at me.
    ///            For an ARH in datalink midcourse guidance the missile itself is invisible, only the launch platform's lock shows (as in reality).
    ///     MAWS — only missiles with a burning motor (exhaust UV) within mawsRange, or within mawsCoastRange while coasting.
    ///            → IR missiles give no radar warning and are seen late once the motor burns out.
    ///   Recommended evasion (geometric rules — the decision belongs to FBW/AI):
    ///     TTI ≤ breakTti                → Break (max maneuver perpendicular to the line of sight)
    ///     radar guided (ARH · SAM · lock) → Beam (horizontal, perpendicular to LOS, Doppler notch) + terrain descent advice (AGL > descentAgl)
    ///     coasting · distant missile     → Drag (run away to bleed its energy)
    ///     IR at long range, burning      → Drag, Beam + flares when close
    ///     large SAM                      → Descend (low in the canyon — terrain masking · clutter vs. the site radar)
    ///     CIWS                           → Extend (out of range)
    ///     AAA (SPAAG)                    → Jink (lateral jinking across the line of fire — breaks lead prediction). Radar mode = RWR "AAA",
    ///                                      optical mode = no RWR warning, AAA_Optical only after seeing near-miss rounds (for visualMemory)
    ///     MANPADS                        → Break + flares. No warning before launch, IRST (integrated in RWR) sees the plume while the motor burns
    /// </summary>
    [DefaultExecutionOrder(-45)]
    public sealed class ThreatManager : MonoBehaviour
    {
        [Header("Sensors")]
        [Tooltip("Off = ignore sensors (omniscient) — for debugging · AI training")]
        public bool simulateSensors = true;
        [Tooltip("RWR detection range (m)")]
        public float rwrRange = 80000f;
        [Tooltip("MAWS: detection range for missiles with burning motors (m)")]
        public float mawsRange = 10000f;
        [Tooltip("MAWS: detection range for coasting missiles (motor off) (m)")]
        public float mawsCoastRange = 2500f;
        [Tooltip("IRST (integrated in RWR): MANPADS motor plume detection range (m) — cannot see infrared aiming before launch")]
        public float irstPlumeRange = 8000f;
        [Tooltip("Optical AAA: how long fire stays recognized after seeing near-miss rounds (tracers · shockwaves) (s)")]
        public float visualMemory = 2f;

        [Header("Evasion rules")]
        [Tooltip("Break if time to impact is at or below this (s)")]
        public float breakTti = 3f;
        [Tooltip("Drag if a coasting missile is farther than this (s)")]
        public float dragTti = 10f;
        [Tooltip("Advise terrain descent above this AGL (m) (radar clutter altitude)")]
        public float descentAgl = 150f;
        [Tooltip("No descent component below this AGL (m) (avoids hitting the ground)")]
        public float floorAgl = 40f;
        [Tooltip("Ground height when there is no terrain (m)")]
        public float fallbackGroundY = 0f;

        readonly List<ThreatInfo> threats = new List<ThreatInfo>();
        readonly Dictionary<(Transform, ThreatCategory), float> firstSeen = new Dictionary<(Transform, ThreatCategory), float>();
        readonly HashSet<(Transform, ThreatCategory)> seenNow = new HashSet<(Transform, ThreatCategory)>();
        readonly List<(Transform, ThreatCategory)> gone = new List<(Transform, ThreatCategory)>();

        /// <summary>Current threats (highest Urgency first).</summary>
        public IReadOnlyList<ThreatInfo> Threats => threats;
        public int Count => threats.Count;
        /// <summary>A radar has a lock on me (RWR "SPIKE").</summary>
        public bool IsSpiked { get; private set; }
        /// <summary>A missile aimed at me is visible.</summary>
        public bool MissileInbound { get; private set; }

        public event Action<ThreatInfo> ThreatAdded;
        public event Action<Transform, ThreatCategory> ThreatRemoved;
        /// <summary>Right after each physics step update.</summary>
        public event Action<ThreatManager> Updated;

        Targetable self;
        Rigidbody body;
        Vector3 lastPos, ownVel;
        bool havePos;

        public Targetable Self => self;

        void Awake()
        {
            self = GetComponent<Targetable>();
            body = GetComponent<Rigidbody>();
        }

        void OnEnable() => FloatingOrigin.Shifted += OnOriginShift;
        void OnDisable() => FloatingOrigin.Shifted -= OnOriginShift;
        void OnOriginShift(Vector3 delta) => lastPos += delta;

        /// <summary>That ship's ThreatManager (null if none).</summary>
        public static ThreatManager Of(Component c) => c != null ? c.GetComponentInParent<ThreatManager>() : null;

        public bool TryGetMostUrgent(out ThreatInfo info)
        {
            if (threats.Count > 0) { info = threats[0]; return true; }
            info = default;
            return false;
        }

        /// <summary>This missile is currently picked up by a sensor (RWR · MAWS · IRST) — condition for showing the RWR symbol.</summary>
        public bool Detects(MissileBase m)
        {
            foreach (var t in threats) if (t.Missile == m) return true;
            return false;
        }

        /// <summary>The missile with the shortest time to impact.</summary>
        public bool TryGetSoonestMissile(out ThreatInfo info)
        {
            info = default;
            float best = float.PositiveInfinity;
            bool found = false;
            foreach (var t in threats)
                if (t.IsMissile && t.TimeToImpact < best) { best = t.TimeToImpact; info = t; found = true; }
            return found;
        }

        public int CountOf(ThreatCategory c)
        {
            int n = 0;
            foreach (var t in threats) if (t.Category == c) n++;
            return n;
        }

        Vector3 OwnVelocity => body != null ? body.linearVelocity : ownVel;

        void FixedUpdate()
        {
            if (havePos) ownVel = (transform.position - lastPos) / Mathf.Max(Time.fixedDeltaTime, 1e-4f);
            lastPos = transform.position;
            havePos = true;
            Refresh();
        }

        /// <summary>Recomputes the threat list (tests may call this directly).</summary>
        public void Refresh()
        {
            threats.Clear();
            seenNow.Clear();
            IsSpiked = MissileInbound = false;
            if (self == null) self = GetComponent<Targetable>();
            Vector3 me = transform.position;
            float agl = Agl(me);

            // missiles
            var all = Targetable.All;
            for (int i = 0; i < all.Count; i++)
            {
                var t = all[i];
                if (!t.IsMissile || !t.IsAlive || self == null || t.faction == self.faction) continue;
                var m = t.Missile;
                var mc = m as MissileController;
                bool aimed = m.target == self || (mc != null && mc.Intended == self);
                if (!aimed) continue;
                float dist = Vector3.Distance(me, m.transform.position);
                var det = DetectMissile(m, mc, dist);
                if (det == ThreatDetection.None) continue;
                var info = Build(m.transform, m.Category, m.transform.position, m.Velocity, agl);
                info.Missile = m;
                info.IsMotorBurning = m.IsMotorBurning;
                info.DetectedBy = det;
                info.IsActiveTerminal = m.IsSeekerRadiating || (mc != null && mc.data != null && mc.data.seeker == SeekerType.CommandGuided
                                                                 && mc.datalink != null && mc.datalink.IsLocking(self));
                bool decoyed = m.target != self;
                Advise(ref info, agl);
                info.Urgency = Mathf.Clamp01(1f - info.TimeToImpact / 30f) * (info.IsMotorBurning ? 1f : 0.8f) * (decoyed ? 0.3f : 1f)
                               + (info.Category == ThreatCategory.SAM_Heavy || info.Category == ThreatCategory.MANPADS_IR ? 0.1f : 0f) + 0.2f;
                Add(info);
                MissileInbound = true;
            }

            // radar locks (excluding missile seekers — classified as missiles above)
            var radars = RadarSensor.Active;
            for (int i = 0; i < radars.Count; i++)
            {
                var r = radars[i];
                if (r == null || r.HostMissile != null || self == null || !r.IsLocking(self) || r.faction == self.faction) continue;
                if (r.GetComponentInParent<SpaagSite>() != null) continue;   // AAA fire control radar — handled as AAA below
                float dist = Vector3.Distance(me, r.Origin);
                if (simulateSensors && dist > rwrRange) continue;
                var info = Build(r.transform, ThreatCategory.RadarLock, r.Origin, r.OwnVelocity, agl);
                info.Radar = r;
                info.TimeToImpact = float.PositiveInfinity;   // a lock alone means no impact
                info.DetectedBy = simulateSensors ? ThreatDetection.Rwr : ThreatDetection.Truth;
                Advise(ref info, agl);
                info.Urgency = 0.15f + 0.15f * Mathf.Clamp01(1f - dist / 40000f);
                Add(info);
                IsSpiked = true;
            }

            // CIWS
            var guns = CiwsTurret.Active;
            for (int i = 0; i < guns.Count; i++)
            {
                var g = guns[i];
                if (g == null || self == null || !g.IsEngaging(self)) continue;
                var info = Build(g.transform, ThreatCategory.CIWS_Fire, g.transform.position, Vector3.zero, agl);
                float bulletSpeed = g.gun != null ? g.gun.muzzleVelocity : 1000f;
                info.TimeToImpact = info.Distance / Mathf.Max(bulletSpeed + info.ClosingSpeed, 1f);   // time of flight of a round fired now
                info.DetectedBy = simulateSensors ? ThreatDetection.Rwr : ThreatDetection.Truth;
                Advise(ref info, agl);
                info.Urgency = 0.5f + 0.3f * Mathf.Clamp01(1f - info.Distance / Mathf.Max(g.range, 1f));
                Add(info);
            }

            // AAA (SPAAG)
            var aaa = SpaagSite.Active;
            for (int i = 0; i < aaa.Count; i++)
            {
                var g = aaa[i];
                if (g == null || !g.IsAlive || self == null) continue;
                bool radarLock = g.RadarLocking(self);
                bool firing = g.IsEngaging(self);
                ThreatCategory cat;
                ThreatDetection det;
                if (radarLock)
                {
                    float dr = Vector3.Distance(me, g.Radar.Origin);
                    if (simulateSensors && dr > rwrRange) continue;
                    cat = ThreatCategory.AAA_Radar;
                    det = simulateSensors ? ThreatDetection.Rwr : ThreatDetection.Truth;
                }
                else if (firing)
                {
                    // optical fire: no radar emission → only known after seeing near-miss rounds
                    bool seen = g.LastNearMissTarget == self && Time.time - g.LastNearMissTime <= visualMemory;
                    if (simulateSensors && !seen) continue;
                    cat = ThreatCategory.AAA_Optical;
                    det = simulateSensors ? ThreatDetection.Visual : ThreatDetection.Truth;
                }
                else continue;
                var info = Build(g.transform, cat, g.transform.position, Vector3.zero, agl);
                info.Radar = radarLock ? g.Radar : null;
                info.DetectedBy = det;
                float range = Mathf.Max(g.CurrentRange, 1f);
                info.TimeToImpact = firing ? info.Distance / Mathf.Max(g.muzzleVelocity + info.ClosingSpeed, 1f) : float.PositiveInfinity;
                Advise(ref info, agl);
                info.Urgency = (firing ? 0.55f : 0.3f) + 0.3f * Mathf.Clamp01(1f - info.Distance / range);
                Add(info);
                if (radarLock) IsSpiked = true;
            }

            threats.Sort((a, b) => b.Urgency.CompareTo(a.Urgency));

            // add · remove events
            gone.Clear();
            foreach (var k in firstSeen.Keys) if (!seenNow.Contains(k)) gone.Add(k);
            foreach (var k in gone)
            {
                firstSeen.Remove(k);
                ThreatRemoved?.Invoke(k.Item1, k.Item2);
            }
            Updated?.Invoke(this);
        }

        ThreatDetection DetectMissile(MissileBase m, MissileController mc, float dist)
        {
            if (!simulateSensors) return ThreatDetection.Truth;
            var d = ThreatDetection.None;
            if (dist <= rwrRange)
            {
                if (m.IsSeekerRadiating) d |= ThreatDetection.Rwr;
                if (mc != null && mc.data != null && mc.data.seeker == SeekerType.CommandGuided && mc.datalink != null && mc.datalink.IsLocking(self))
                    d |= ThreatDetection.Rwr;   // tracking radar of a command-guiding site
                if (mc == null) d |= ThreatDetection.Rwr;   // the old simple homing missile (HomingMissile) is always visible (same as the old HUD)
            }
            if ((m.IsMotorBurning && dist <= mawsRange) || dist <= mawsCoastRange) d |= ThreatDetection.Maws;
            if (m.Category == ThreatCategory.MANPADS_IR && m.IsMotorBurning && dist <= irstPlumeRange) d |= ThreatDetection.Irst;   // IRST: launch plume
            return d;
        }

        ThreatInfo Build(Transform src, ThreatCategory cat, Vector3 pos, Vector3 vel, float agl)
        {
            Vector3 rel = pos - transform.position;
            float dist = rel.magnitude;
            Vector3 los = dist > 1e-3f ? rel / dist : transform.forward;
            float closing = -Vector3.Dot(vel - OwnVelocity, los);
            return new ThreatInfo
            {
                ThreatSource = src,
                Category = cat,
                WorldDirection = los,
                Direction = transform.InverseTransformDirection(los),
                Distance = dist,
                ClosingSpeed = closing,
                TimeToImpact = closing > 1f ? dist / closing : float.PositiveInfinity,
                IsMotorBurning = false,
            };
        }

        void Add(ThreatInfo info)
        {
            var key = (info.ThreatSource, info.Category);
            seenNow.Add(key);
            bool isNew = !firstSeen.TryGetValue(key, out float t0);
            if (isNew) firstSeen[key] = t0 = Time.time;
            info.FirstSeen = t0;
            threats.Add(info);
            if (isNew) ThreatAdded?.Invoke(info);
        }

        /// <summary>Recommended evasion (computed in world → converted to local).</summary>
        void Advise(ref ThreatInfo t, float agl)
        {
            Vector3 los = t.WorldDirection;
            Vector3 v = OwnVelocity;
            Vector3 beam = Vector3.Cross(Vector3.up, los);
            if (beam.sqrMagnitude < 1e-4f) beam = transform.right;   // threat directly above/below
            beam.Normalize();
            if (Vector3.Dot(beam, v) < 0f) beam = -beam;             // toward where we're already going (keeps energy)
            Vector3 drag = new Vector3(-los.x, 0f, -los.z);
            drag = drag.sqrMagnitude > 1e-4f ? drag.normalized : -transform.forward;
            Vector3 brk = v - Vector3.Dot(v, los) * los;
            brk = brk.sqrMagnitude > 1f ? brk.normalized : beam;

            bool canDescend = agl > floorAgl;
            bool wantDescend = agl > descentAgl && canDescend;
            Vector3 dir;
            EvasionManeuver man;
            bool descent = false;
            switch (t.Category)
            {
                case ThreatCategory.CIWS_Fire:
                    man = EvasionManeuver.Extend;
                    dir = (drag + beam * 0.5f).normalized;
                    break;
                case ThreatCategory.AAA_Radar:
                case ThreatCategory.AAA_Optical:
                    man = EvasionManeuver.Jink;   // lateral across the line of fire (left/right every round flight time — chaff · flares useless)
                    dir = beam;
                    break;
                case ThreatCategory.MANPADS_IR:
                    man = EvasionManeuver.Break;  // flares + hard turn (short range · high G → no time to drag)
                    dir = brk;
                    break;
                case ThreatCategory.RadarLock:
                    man = EvasionManeuver.Beam;
                    dir = beam;
                    descent = wantDescend;
                    break;
                default:
                    if (t.TimeToImpact <= breakTti)
                    {
                        man = EvasionManeuver.Break;
                        dir = brk;
                    }
                    else if (t.Category == ThreatCategory.SAM_Heavy)
                    {
                        man = wantDescend ? EvasionManeuver.Descend : EvasionManeuver.Beam;
                        dir = beam;
                        descent = wantDescend;
                    }
                    else if (!t.IsMotorBurning && t.TimeToImpact > dragTti)
                    {
                        man = EvasionManeuver.Drag;
                        dir = drag;
                    }
                    else if (t.Category == ThreatCategory.IR_Missile)
                    {
                        man = t.TimeToImpact > dragTti ? EvasionManeuver.Drag : EvasionManeuver.Beam;
                        dir = man == EvasionManeuver.Drag ? drag : beam;
                    }
                    else
                    {
                        man = EvasionManeuver.Beam;
                        dir = beam;
                        descent = wantDescend;
                    }
                    break;
            }
            if (descent) dir = (dir + Vector3.down * 0.6f).normalized;
            t.RecommendedManeuver = man;
            t.RecommendTerrainDescent = descent;
            t.RecommendedEvasion = transform.InverseTransformDirection(dir);
        }

        float Agl(Vector3 p)
        {
            var a = GroundProbe.AltitudeAgl(p);
            return a ?? p.y - fallbackGroundY;
        }
    }
}
