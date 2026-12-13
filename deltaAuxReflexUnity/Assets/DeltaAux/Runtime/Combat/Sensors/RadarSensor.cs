using System;
using System.Collections.Generic;
using DeltaAux.Flight;
using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>Reason for a detection failure · lock release (HUD · log · tests).</summary>
    public enum RadarLoss { None, OutOfRange, OutOfCone, TerrainMasked, Clutter, Notched, Chaff, TargetDestroyed, Released }

    /// <summary>Doppler notch reference speed.</summary>
    public enum NotchReference
    {
        /// <summary>Target's ground-referenced line-of-sight speed (real pulse Doppler: notched when it matches ground clutter speed) — correct even when the radar moves.</summary>
        GroundReferenced,
        /// <summary>Closing speed relative to the radar (Dot(targetVel − radarVel, LOS)) — same as above for a stationary radar.</summary>
        RelativeToRadar,
    }

    /// <summary>Result of one detection check.</summary>
    public struct RadarReturn
    {
        public bool detected;
        public RadarLoss reason;
        public float distance;
        /// <summary>Relative closing speed (m/s, + = approaching) = −Dot(targetVel − radarVel, LOS).</summary>
        public float closingSpeed;
        /// <summary>Magnitude of the line-of-sight speed used for the notch check (m/s).</summary>
        public float notchVelocity;
        /// <summary>Ground clutter strength 0..1 (look-down × low altitude · ground background).</summary>
        public float clutter;
        /// <summary>Background is the ground (the LOS extension hits the ground or looking down).</summary>
        public bool groundBackdrop;
        /// <summary>Effective detection range against this target (RCS · clutter included, m).</summary>
        public float effectiveRange;
    }

    /// <summary>
    /// Pulse-Doppler radar — shared by enemy fighters · SAM sites · ARH missile seekers.
    ///
    ///   Search: every searchInterval it sweeps opposing-side targets and updates Contacts.
    ///   Track (STT lock): after Lock(t), checked every physics step — on failure the lock drops immediately (terrain · notch) or probabilistically (clutter).
    ///
    ///   Check order:
    ///     1) range: effective range = maxRange × (RCS / 5 m²)^¼ × clutter reduction
    ///     2) scan cone: within azimuth · elevation half angles
    ///     3) terrain masking: if the radar → target Linecast hits terrain · obstacles, immediately undetectable · lock released
    ///     4) ground clutter: the steeper the look-down angle × the lower the target AGL (≤ clutterAgl), the sharper the drop in range · lock hold probability.
    ///        ground background = looking down, or the LOS extension hits the ground (mountains etc.)
    ///     5) Doppler notch: ground background and |LOS speed| ≤ notchSpeed (≈ beam maneuver 90° ± 10°) → caught in the Doppler filter, detection lost
    ///     6) chaff: while tracking, if chaff is in the same resolution cell (angle · range) with overlapping Doppler, the lock probabilistically moves to the chaff
    /// </summary>
    [DefaultExecutionOrder(-50)]   // updates tracks before ThreatManager (-45) · missiles
    public sealed class RadarSensor : MonoBehaviour
    {
        [Header("Coverage")]
        public Faction faction = Faction.Enemy;
        [Tooltip("Max detection range for an RCS 5 m² target (m)")]
        public float maxRange = 20000f;
        [Tooltip("Azimuth scan half angle (°, 180 = all-around)")]
        [Range(1f, 180f)] public float azimuthHalfDeg = 60f;
        [Tooltip("Elevation scan half angle (°, 90 = fully up and down)")]
        [Range(1f, 90f)] public float elevationHalfDeg = 60f;
        [Tooltip("Scan cone reference direction (empty = this object). For rotating antennas etc.")]
        public Transform antenna;
        [Tooltip("Search update interval (s)")]
        public float searchInterval = 0.5f;
        [Tooltip("Use search mode (off for missile seekers — lock only)")]
        public bool search = true;

        [Header("Terrain masking")]
        [Tooltip("Terrain · obstacle layers (empty = Default + World)")]
        public LayerMask terrainMask;

        [Header("Ground clutter (look-down)")]
        [Tooltip("Targets at or below this AGL (m) get max clutter")]
        public float clutterAgl = 150f;
        [Tooltip("No clutter at or above this AGL (m)")]
        public float clutterFadeAgl = 600f;
        [Tooltip("Max clutter at this look-down angle (°) (0° = horizontal)")]
        public float lookDownFullDeg = 3f;
        [Tooltip("Detection range multiplier at max clutter")]
        [Range(0.05f, 1f)] public float clutterRangeFactor = 0.3f;
        [Tooltip("Probability the lock holds for 1 second at max clutter")]
        [Range(0f, 1f)] public float clutterHoldPerSecond = 0.55f;
        [Tooltip("Ground background if the LOS extension hits the ground within this distance (m)")]
        public float backdropRange = 15000f;
        [Tooltip("Ground height when there is no terrain (m)")]
        public float fallbackGroundY = 0f;

        [Header("Doppler notch")]
        public NotchReference notchReference = NotchReference.GroundReferenced;
        [Tooltip("Notched when |LOS speed| is at or below this (m/s) and the background is the ground")]
        public float notchSpeed = 40f;

        [Header("Chaff")]
        [Tooltip("Angular resolution (°) — chaff and target within this share a cell")]
        public float chaffAngleDeg = 2.5f;
        [Tooltip("Range gate (m)")]
        public float chaffRangeGate = 300f;
        [Tooltip("Doppler gate (m/s) — the LOS speed difference between chaff and target must be within this to transfer")]
        public float chaffDopplerGate = 60f;
        [Tooltip("Base transfer probability per qualifying chaff")]
        [Range(0f, 1f)] public float chaffSeduceChance = 0.6f;
        [Tooltip("Chaff resistance (ECCM) 0..1")]
        [Range(0f, 1f)] public float chaffResistance = 0f;

        [Tooltip("Random seed for checks (0 = random)")]
        public int seed;

        static readonly List<RadarSensor> active = new List<RadarSensor>();
        public static IReadOnlyList<RadarSensor> Active => active;

        /// <summary>The real target currently tracked (null if transferred to chaff).</summary>
        public Targetable LockedTarget { get; private set; }
        /// <summary>Decoy tracked after transferring to chaff.</summary>
        public Countermeasure SeducedBy { get; private set; }
        public bool IsTracking => LockedTarget != null || SeducedBy != null;
        /// <summary>Track point (target or chaff) — where the missile datalink · seeker heads.</summary>
        public Vector3 TrackPosition { get; private set; }
        public Vector3 TrackVelocity { get; private set; }
        public float TrackAge { get; private set; }
        public RadarReturn LastReturn { get; private set; }
        public RadarLoss LastLoss { get; private set; }
        /// <summary>Powered · emitting (detected by RWR). Missile seekers stay off until Pitbull.</summary>
        public bool Emitting { get; set; } = true;
        /// <summary>Missile carrying this radar (ARH seeker). ThreatManager classifies it as a missile threat, not a radar lock.</summary>
        public MissileBase HostMissile { get; set; }

        /// <summary>Targets visible in search mode.</summary>
        public IReadOnlyList<Targetable> Contacts => contacts;

        /// <summary>The radar's own velocity (empty = from Rigidbody / position change).</summary>
        public Func<Vector3> VelocityProvider { get; set; }

        public event Action<Targetable> Locked;
        public event Action<Targetable, RadarLoss> LockLost;
        public event Action<Countermeasure> Seduced;

        readonly List<Targetable> contacts = new List<Targetable>();
        readonly HashSet<Countermeasure> rolledChaff = new HashSet<Countermeasure>();
        System.Random rng;
        Rigidbody body;
        Vector3 lastPos, ownVel;
        bool havePos;
        float searchLeft;

        public Vector3 Origin => (antenna != null ? antenna : transform).position;
        Transform Frame => antenna != null ? antenna : transform;

        int Mask => terrainMask.value != 0 ? terrainMask.value
            : (1 << 0) | (LayerMask.NameToLayer(CombatLayers.World) >= 0 ? 1 << LayerMask.NameToLayer(CombatLayers.World) : 0);

        public Vector3 OwnVelocity => VelocityProvider != null ? VelocityProvider()
            : body != null ? body.linearVelocity : ownVel;

        void Awake()
        {
            body = GetComponentInParent<Rigidbody>();
            rng = seed != 0 ? new System.Random(seed) : new System.Random(Guid.NewGuid().GetHashCode());
        }

        void OnEnable()
        {
            active.Add(this);
            FloatingOrigin.Shifted += OnOriginShift;
        }

        void OnOriginShift(Vector3 delta)
        {
            lastPos += delta;
            TrackPosition += delta;
        }

        void OnDisable()
        {
            FloatingOrigin.Shifted -= OnOriginShift;
            active.Remove(this);
            if (IsTracking) Drop(RadarLoss.Released);
        }

        void FixedUpdate()
        {
            float dt = Time.fixedDeltaTime;
            Vector3 p = Origin;
            if (havePos && dt > 0f) ownVel = (p - lastPos) / dt;
            lastPos = p;
            havePos = true;

            if (search && Emitting)
            {
                searchLeft -= dt;
                if (searchLeft <= 0f)
                {
                    searchLeft = searchInterval;
                    Scan();
                }
            }
            if (IsTracking) UpdateTrack(dt);
        }

        // ─────────────────────────────────────────────
        //  Search · lock
        // ─────────────────────────────────────────────

        /// <summary>Updates the list of currently visible opposing targets (no randomness — detection only).</summary>
        public void Scan()
        {
            contacts.Clear();
            foreach (var t in Targetable.All)
            {
                if (!t.IsAlive || t.faction == faction) continue;
                if (HostMissile != null && t.IsMissile) continue;
                if (Evaluate(t).detected) contacts.Add(t);
            }
        }

        /// <summary>Tries to lock a target. true if detected right now.</summary>
        public bool Lock(Targetable t)
        {
            if (!Targetable.Valid(t) || !Emitting) return false;
            var r = Evaluate(t);
            LastReturn = r;
            if (!r.detected)
            {
                LastLoss = r.reason;
                return false;
            }
            bool changed = LockedTarget != t;
            LockedTarget = t;
            SeducedBy = null;
            rolledChaff.Clear();
            TrackPosition = t.Position;
            TrackVelocity = t.Velocity;
            TrackAge = 0f;
            LastLoss = RadarLoss.None;
            if (changed) Locked?.Invoke(t);
            return true;
        }

        public void Unlock()
        {
            if (IsTracking) Drop(RadarLoss.Released);
        }

        /// <summary>This radar has t locked (STT) and is emitting — RWR "SPIKE".</summary>
        public bool IsLocking(Targetable t) => Emitting && t != null && LockedTarget == t;

        void UpdateTrack(float dt)
        {
            TrackAge += dt;
            if (!Emitting) { Drop(RadarLoss.Released); return; }
            if (SeducedBy != null)
            {
                // chasing chaff: held while the chaff is visible to the radar, lost once it disperses
                if (!SeducedBy.Alive || SeducedBy.RadarStrength < 1f) { Drop(RadarLoss.Chaff); return; }
                var rc = EvaluatePoint(SeducedBy.Position, SeducedBy.Velocity, SeducedBy.RadarStrength, null);
                if (!rc.detected) { Drop(rc.reason); return; }
                TrackPosition = SeducedBy.Position;
                TrackVelocity = SeducedBy.Velocity;
                return;
            }
            if (!Targetable.Valid(LockedTarget)) { Drop(RadarLoss.TargetDestroyed); return; }

            var r = Evaluate(LockedTarget);
            LastReturn = r;
            if (!r.detected) { Drop(r.reason); return; }
            // clutter: lock hold probability (hold per second → hold^dt per step)
            if (r.clutter > 0f)
            {
                float holdPerSec = Mathf.Lerp(1f, clutterHoldPerSecond, r.clutter);
                if (holdPerSec < 1f && rng.NextDouble() > Math.Pow(holdPerSec, dt)) { Drop(RadarLoss.Clutter); return; }
            }
            TrackPosition = LockedTarget.Position;
            TrackVelocity = LockedTarget.Velocity;
            CheckChaff(r);
        }

        /// <summary>If chaff overlaps the track cell, probabilistically transfers the lock to the chaff (checked only once per chaff).</summary>
        void CheckChaff(in RadarReturn tr)
        {
            var cms = Countermeasure.All;
            if (cms.Count == 0) return;
            Vector3 o = Origin;
            Vector3 toT = TrackPosition - o;
            float tDist = toT.magnitude;
            float tRadial = Vector3.Dot(TrackVelocity - NotchFrameVelocity, toT / Mathf.Max(tDist, 0.01f));
            for (int i = 0; i < cms.Count; i++)
            {
                var c = cms[i];
                if (c.type != CountermeasureType.Chaff || c.faction == faction || !c.Alive || c.RadarStrength < 1f) continue;
                if (rolledChaff.Contains(c)) continue;
                Vector3 toC = c.Position - o;
                float cDist = toC.magnitude;
                if (Mathf.Abs(cDist - tDist) > chaffRangeGate) continue;
                if (Vector3.Angle(toT, toC) > chaffAngleDeg) continue;
                // same cell — checked while the reflective area blooms (once after bloom)
                if (c.Age < 0.2f) continue;
                rolledChaff.Add(c);
                float cRadial = Vector3.Dot(c.Velocity - NotchFrameVelocity, toC / Mathf.Max(cDist, 0.01f));
                if (Mathf.Abs(cRadial - tRadial) > chaffDopplerGate) continue;   // Doppler differs, so it's distinguishable
                float rcsT = SignatureProfile.RcsOf(LockedTarget);
                float ratio = c.RadarStrength / (c.RadarStrength + rcsT);
                float p = chaffSeduceChance * (1f - chaffResistance) * Mathf.Clamp01(ratio * 1.25f);
                if (rng.NextDouble() < p)
                {
                    var lost = LockedTarget;
                    LockedTarget = null;
                    SeducedBy = c;
                    TrackPosition = c.Position;
                    TrackVelocity = c.Velocity;
                    LastLoss = RadarLoss.Chaff;
                    Seduced?.Invoke(c);
                    LockLost?.Invoke(lost, RadarLoss.Chaff);
                    return;
                }
            }
        }

        void Drop(RadarLoss why)
        {
            var lost = LockedTarget;
            LockedTarget = null;
            SeducedBy = null;
            LastLoss = why;
            rolledChaff.Clear();
            if (lost != null) LockLost?.Invoke(lost, why);
            else LockLost?.Invoke(null, why);
        }

        // ─────────────────────────────────────────────
        //  Checks
        // ─────────────────────────────────────────────

        Vector3 NotchFrameVelocity => notchReference == NotchReference.RelativeToRadar ? OwnVelocity : Vector3.zero;

        /// <summary>Checks one target (no random factor).</summary>
        public RadarReturn Evaluate(Targetable t)
        {
            if (!Targetable.Valid(t)) return new RadarReturn { reason = RadarLoss.TargetDestroyed };
            return EvaluatePoint(t.Position, t.Velocity, SignatureProfile.RcsOf(t), t);
        }

        /// <summary>Checks an arbitrary point (rcs m², self = target ignored by the terrain ray).</summary>
        public RadarReturn EvaluatePoint(Vector3 pos, Vector3 vel, float rcs, Targetable self)
        {
            var r = new RadarReturn();
            Vector3 o = Origin;
            Vector3 d = pos - o;
            float dist = d.magnitude;
            r.distance = dist;
            if (dist < 0.01f) { r.detected = true; return r; }
            Vector3 los = d / dist;
            r.closingSpeed = -Vector3.Dot(vel - OwnVelocity, los);

            // 2) scan cone (radar coordinates: +Z ahead)
            Vector3 l = Frame.InverseTransformDirection(los);
            float az = Mathf.Atan2(l.x, l.z) * Mathf.Rad2Deg;
            float el = Mathf.Atan2(l.y, new Vector2(l.x, l.z).magnitude) * Mathf.Rad2Deg;
            if (Mathf.Abs(az) > azimuthHalfDeg || Mathf.Abs(el) > elevationHalfDeg) { r.reason = RadarLoss.OutOfCone; return r; }

            // 4) clutter: look-down × low altitude, or ground behind the LOS extension
            float agl = Agl(pos);
            float lowAlt = 1f - Mathf.Clamp01((agl - clutterAgl) / Mathf.Max(clutterFadeAgl - clutterAgl, 1f));
            float lookDownDeg = -Mathf.Asin(Mathf.Clamp(los.y, -1f, 1f)) * Mathf.Rad2Deg;   // + = looking down
            float lookDown = Mathf.Clamp01(lookDownDeg / Mathf.Max(lookDownFullDeg, 0.01f));
            bool backdrop = lookDownDeg > 0.25f || BackdropIsGround(pos, los);
            r.groundBackdrop = backdrop;
            r.clutter = backdrop ? Mathf.Max(lookDown, 0.5f) * lowAlt : 0f;

            // 1) range (radar equation: R ∝ RCS^¼)
            float rcsScale = Mathf.Pow(Mathf.Max(rcs, 0.01f) / SignatureProfile.DefaultRcs, 0.25f);
            r.effectiveRange = maxRange * rcsScale * Mathf.Lerp(1f, clutterRangeFactor, r.clutter);
            if (dist > r.effectiveRange) { r.reason = r.clutter > 0.01f && dist <= maxRange * rcsScale ? RadarLoss.Clutter : RadarLoss.OutOfRange; return r; }

            // 3) terrain masking
            if (Masked(o, pos, self)) { r.reason = RadarLoss.TerrainMasked; return r; }

            // 5) Doppler notch (only with a ground background — against the sky there's no clutter so even 0 Doppler is visible)
            r.notchVelocity = Mathf.Abs(Vector3.Dot(vel - NotchFrameVelocity, los));
            if (backdrop && r.notchVelocity <= notchSpeed) { r.reason = RadarLoss.Notched; return r; }

            r.detected = true;
            return r;
        }

        bool Masked(Vector3 from, Vector3 to, Targetable self)
        {
            if (!Physics.Linecast(from, to, out var hit, Mask, QueryTriggerInteraction.Ignore)) return false;
            if (self != null && hit.collider.GetComponentInParent<Targetable>() == self) return false;
            // hit the radar itself (site body etc.): retry beyond it
            if (hit.collider.transform.IsChildOf(transform.root))
            {
                Vector3 dir = (to - from).normalized;
                return Physics.Linecast(hit.point + dir * 0.05f, to, Mask, QueryTriggerInteraction.Ignore);
            }
            return true;
        }

        bool BackdropIsGround(Vector3 pos, Vector3 los)
        {
            if (los.y >= 0f && Terrain.activeTerrains.Length == 0) return false;   // flat floor only: looking up is sky
            if (Physics.Raycast(pos + los * 2f, los, backdropRange, Mask, QueryTriggerInteraction.Ignore)) return true;
            if (los.y < 0f) return true;   // looking down is ground even outside the terrain
            return false;
        }

        /// <summary>Altitude above terrain (relative to fallbackGroundY without terrain).</summary>
        public float Agl(Vector3 p)
        {
            var a = GroundProbe.AltitudeAgl(p);
            return a ?? p.y - fallbackGroundY;
        }

        // for tests
        public void ReseedForTest(int s) => rng = new System.Random(s);
    }
}
