using DeltaAux.Flight;
using System;
using System.Collections.Generic;
using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>Source of the information currently used for guidance.</summary>
    public enum GuidanceSource { None, Seeker, Datalink, Memory }

    /// <summary>
    /// Modular missile — just swap MissileData (ScriptableObject) for IR short range / ARH medium range / large SAM.
    ///
    ///   propulsion: Boost (high thrust) → Sustain (cruise) → Coast (0 thrust, slowed by drag · available G drops)
    ///   guidance: true proportional navigation a = N · Vc · (Ω × r̂) (+ APN: N/2 · target accel perpendicular component) + gravity compensation, |a| ≤ available G
    ///   seekers:
    ///     IR            — tracks when heat/distance² ≥ 1. Gimbal · (rear-aspect) field of view. Probabilistic transfer when flares overlap the view.
    ///     ActiveRadar   — midcourse: launch platform radar datalink (last estimated position if lost) → built-in RadarSensor at Pitbull range.
    ///     CommandGuided — follows the site radar track point to the end (guidance lost if the site loses it to notching · terrain · chaff).
    ///   fuze: ray over the travelled segment (direct hit) + proximity fuze (detonates at the closest point of approach (CPA) after entering proximityRadius).
    ///   self-destruct: max flight time · below min speed while coasting · ground impact.
    /// The smoke trail (MissileExhaustFx) is detached right before detonation so the smoke stays in the sky.
    /// </summary>
    public sealed class MissileController : MissileBase
    {
        public MissileData data;
        [Tooltip("Midcourse datalink / command guidance radar (launch platform)")]
        public RadarSensor datalink;
        public MissileExhaustFx exhaust;

        public const float G = 9.81f;

        Vector3 vel;
        float time, lastTrackTime = -999f, reacquireLeft, noTargetTime;
        MotorPhase phase = MotorPhase.Boost;
        Targetable intended;
        Countermeasure decoy;
        RadarSensor seekerRadar;
        bool pitbull, lostRaised;
        Vector3 trackPos, trackVel, trackAcc, prevTrackVel;
        bool havePrevTrackVel;
        int sweepMask;
        Targetable self;
        System.Random rng;
        readonly HashSet<Countermeasure> rolledFlares = new HashSet<Countermeasure>();
        Vector3 lastCmd;

        public override float Speed => vel.magnitude;
        public override Vector3 Velocity => vel;
        public override MotorPhase Phase => phase;
        public override bool IsMotorBurning => !Done && phase != MotorPhase.Coast;
        public override ThreatCategory Category => data != null ? data.threatCategory : ThreatCategory.ARH_Missile;
        public override bool IsSeekerRadiating => pitbull && seekerRadar != null && seekerRadar.Emitting && seekerRadar.IsTracking;
        public override float AvailableAccel => AvailableG * G;

        /// <summary>Target aimed at on launch (kept even when diverted to a decoy).</summary>
        public Targetable Intended => intended;
        /// <summary>Decoy being chased (flare · chaff), null if none.</summary>
        public Countermeasure Decoy => decoy != null ? decoy : seekerRadar != null ? seekerRadar.SeducedBy : datalink != null && Source == GuidanceSource.Datalink ? datalink.SeducedBy : null;
        public bool IsPitbull => pitbull;
        public RadarSensor SeekerRadar => seekerRadar;
        public GuidanceSource Source { get; private set; }
        public float FlightTime => time;
        /// <summary>Time flown without finding the target (s) — self-destructs at lostTargetSelfDestruct.</summary>
        public float NoTargetTime => noTargetTime;
        /// <summary>Max lateral acceleration available right now (G).</summary>
        public float AvailableG => data == null ? 0f : data.maxG * Mathf.Min(1f, Sq(Speed / Mathf.Max(data.gReferenceSpeed, 1f))) * Density;
        /// <summary>Last guidance command lateral acceleration (G).</summary>
        public float CommandG => lastCmd.magnitude / G;
        public Vector3 TrackPoint => trackPos;
        public float Density => data != null ? Mathf.Exp(-Mathf.Max(transform.position.y, 0f) / Mathf.Max(data.densityScaleHeight, 1f)) : 1f;

        /// <summary>Launches a missile (prefab shape if available, otherwise body · trail built in code).</summary>
        public static MissileController Launch(MissileData data, Faction faction, Vector3 pos, Quaternion rot,
                                               Vector3 platformVelocity, Targetable target, RadarSensor datalink = null, int seed = 0)
        {
            CombatLayers.CheckLayers();
            var go = new GameObject($"{(faction == Faction.Player ? "Player" : "Enemy")}{data.displayName}");
            go.layer = CombatLayers.Layer(faction == Faction.Player ? CombatLayers.PlayerProjectile : CombatLayers.EnemyProjectile);
            go.transform.SetPositionAndRotation(pos, rot);

            var col = go.AddComponent<CapsuleCollider>();   // so rounds · line-of-sight rays hit it (trigger)
            col.direction = 2;
            col.radius = Mathf.Max(data.radius * 2f, 0.3f);
            col.height = data.length;
            col.isTrigger = true;
            var rb = go.AddComponent<Rigidbody>();
            rb.isKinematic = true;
            rb.useGravity = false;

            MissileExhaustFx fx = null;
            if (data.prefab != null)
            {
                var model = Instantiate(data.prefab, go.transform, false);
                model.name = "Model";
                fx = model.GetComponentInChildren<MissileExhaustFx>(true);
                if (fx != null) { fx.settings = data.exhaust; fx.CreateParts(); }
            }
            else BuildBody(go.transform, data);
            if (fx == null) fx = MissileExhaustFx.Build(go.transform, -data.length * 0.5f, data.exhaust);

            var m = go.AddComponent<MissileController>();
            m.data = data;
            m.faction = faction;
            m.target = target;
            m.intended = target;
            m.datalink = datalink;
            m.exhaust = fx;
            m.vel = platformVelocity + go.transform.forward * data.launchSpeed;
            m.rng = seed != 0 ? new System.Random(seed) : new System.Random(Guid.NewGuid().GetHashCode());
            if (target != null) { m.trackPos = target.Position; m.trackVel = target.Velocity; m.lastTrackTime = 0f; }
            if (data.seeker == SeekerType.ActiveRadar) m.BuildSeekerRadar();

            var t = go.AddComponent<Targetable>();   // after MissileController (Targetable.Awake looks for the missile)
            t.kind = ContactKind.Missile;
            t.faction = faction;
            return m;
        }

        static void BuildBody(Transform root, MissileData d)
        {
            var body = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            DestroyImmediate(body.GetComponent<Collider>());
            body.name = "Body";
            body.transform.SetParent(root, false);
            body.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
            body.transform.localScale = new Vector3(d.radius * 2f, d.length * 0.5f, d.radius * 2f);
            var mr = body.GetComponent<MeshRenderer>();
            mr.sharedMaterial = BodyMaterial(d.bodyColor);
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            for (int i = 0; i < 4; i++)   // tail fins
            {
                var fin = GameObject.CreatePrimitive(PrimitiveType.Cube);
                DestroyImmediate(fin.GetComponent<Collider>());
                fin.name = "Fin";
                fin.transform.SetParent(root, false);
                fin.transform.localRotation = Quaternion.Euler(0f, 0f, 45f + i * 90f);
                fin.transform.localPosition = fin.transform.localRotation * new Vector3(0f, d.radius * 2.2f, 0f) + new Vector3(0f, 0f, -d.length * 0.4f);
                fin.transform.localScale = new Vector3(d.radius * 0.25f, d.radius * 2.6f, d.length * 0.12f);
                fin.GetComponent<MeshRenderer>().sharedMaterial = mr.sharedMaterial;
            }
        }

        static readonly Dictionary<Color, Material> bodyMats = new Dictionary<Color, Material>();
        static Material BodyMaterial(Color c)
        {
            if (!bodyMats.TryGetValue(c, out var m) || m == null) bodyMats[c] = m = CombatFx.MakeUnlit(c, false);
            return m;
        }

        void BuildSeekerRadar()
        {
            var sg = new GameObject("Seeker");
            sg.transform.SetParent(transform, false);
            sg.SetActive(false);
            seekerRadar = sg.AddComponent<RadarSensor>();
            seekerRadar.faction = faction;
            seekerRadar.search = false;
            seekerRadar.antenna = transform;
            data.radar.ApplyTo(seekerRadar);
            seekerRadar.HostMissile = this;
            seekerRadar.VelocityProvider = () => vel;
            seekerRadar.Emitting = false;   // no emission until Pitbull (invisible to RWR)
            seekerRadar.LockLost += OnSeekerLost;
            sg.SetActive(true);
        }

        void Start()
        {
            self = GetComponent<Targetable>();
            // direct hit ray: hostile ships + debris + terrain (Default)
            int terrain = 1 << 0;
            sweepMask = (faction == Faction.Player ? CombatLayers.PlayerShotMask : CombatLayers.EnemyShotMask) | terrain;
            if (seekerRadar != null && datalink == null && intended != null
                && Vector3.Distance(transform.position, intended.Position) <= data.pitbullDistance)
                GoActive();   // fired close without a datalink → own radar right away (fire and forget)
        }

        // ─────────────────────────────────────────────
        //  Flight
        // ─────────────────────────────────────────────

        void FixedUpdate()
        {
            if (Done || data == null) return;
            float dt = Time.fixedDeltaTime;
            time += dt;
            UpdatePhase();

            bool track = UpdateSeeker(dt);
            // time without a target (reset to 0 only while actually tracking via seeker · datalink)
            bool real = Source == GuidanceSource.Seeker || Source == GuidanceSource.Datalink;
            noTargetTime = real || time < data.guidanceDelay ? 0f : noTargetTime + dt;
            if (data.lostTargetSelfDestruct > 0f && noTargetTime >= data.lostTargetSelfDestruct)
            {
                Detonate(null, transform.position, false);   // lost target self-destruct
                return;
            }
            Vector3 pos = transform.position;
            float v = Mathf.Max(vel.magnitude, 0.01f);
            Vector3 fwd = vel / v;

            // guidance acceleration (lateral)
            Vector3 gravity = data.gravity ? Vector3.down * G : Vector3.zero;
            Vector3 cmd = Vector3.zero;
            if (time >= data.guidanceDelay && track) cmd = ProNav(pos, trackPos, trackVel, trackAcc);
            Vector3 gPerp = gravity - Vector3.Dot(gravity, fwd) * fwd;
            cmd -= gPerp;   // autopilot gravity compensation (keeps flying straight without tracking)
            cmd -= Vector3.Dot(cmd, fwd) * fwd;
            float aMax = AvailableG * G;
            if (cmd.magnitude > aMax) cmd = cmd.normalized * aMax;
            lastCmd = cmd;

            // thrust · drag
            float thrust = phase == MotorPhase.Boost ? data.boostAccel : phase == MotorPhase.Sustain ? data.sustainAccel : 0f;
            float rho = Density;
            float drag = data.dragK * rho * v * v + data.inducedDrag * cmd.sqrMagnitude / v;
            Vector3 accel = fwd * (thrust - drag) + cmd + gravity;

            vel += accel * dt;
            Vector3 step = vel * dt;
            Vector3 to = pos + step;
            Traveled += step.magnitude;

            // direct hit (ray over the travelled segment — no high-speed tunneling)
            if (Physics.Raycast(pos, step, out var hit, step.magnitude, sweepMask, QueryTriggerInteraction.Ignore))
            {
                transform.position = hit.point;
                Detonate(hit.collider, hit.point, true);
                return;
            }

            // proximity fuze: if the CPA falls within this step and that distance is inside the radius, detonate at that point
            if (time >= data.fuzeArmTime && Fuze(pos, to, dt, out var victim, out float k))
            {
                transform.position = Vector3.Lerp(pos, to, k);
                Detonate(victim, transform.position, false);
                return;
            }

            transform.position = to;
            if (vel.sqrMagnitude > 1e-4f) transform.rotation = Quaternion.LookRotation(vel, transform.up);

            // off the map → self-destruct (in a scene with terrain, if not above any terrain · water)
            if (data.destructOutsideMap && Terrain.activeTerrains.Length > 0 && DeltaAux.Flight.GroundProbe.AltitudeAgl(to) == null)
            {
                Detonate(null, to, false);
                return;
            }

            if (time >= data.maxFlightTime || (phase == MotorPhase.Coast && Speed < data.minSpeed))
            {
                Detonate(null, transform.position, false);   // energy depleted · timed out → self-destruct
                return;
            }
            if (MaxDistance > 0f && Traveled >= MaxDistance) Detonate(null, transform.position, false);
        }

        void UpdatePhase()
        {
            var p = time < data.boostTime ? MotorPhase.Boost
                : time < data.boostTime + data.sustainTime ? MotorPhase.Sustain : MotorPhase.Coast;
            if (p == phase) return;
            phase = p;
            if (exhaust != null) exhaust.SetPhase(p);
        }

        /// <summary>
        /// True proportional navigation: Ω = (r × v_r)/|r|², Vc = −r̂·v_r, a = N·Vc·(Ω × r̂). With APN + N/2 · the LOS-perpendicular component of target accel.
        /// </summary>
        Vector3 ProNav(Vector3 mPos, Vector3 tPos, Vector3 tVel, Vector3 tAcc)
        {
            Vector3 r = tPos - mPos;
            float r2 = r.sqrMagnitude;
            if (r2 < 1f) return Vector3.zero;
            Vector3 rHat = r / Mathf.Sqrt(r2);
            Vector3 vr = tVel - vel;
            Vector3 omega = Vector3.Cross(r, vr) / r2;
            float vc = -Vector3.Dot(rHat, vr);
            // if receding (chase failed), use the minimum closing speed — still turns toward the line of sight
            vc = Mathf.Max(vc, Speed * 0.25f);
            Vector3 a = data.navConstant * vc * Vector3.Cross(omega, rHat);
            if (data.augmented)
            {
                Vector3 aT = tAcc - Vector3.Dot(tAcc, rHat) * rHat;
                a += 0.5f * data.navConstant * aT;
            }
            // if the target is nearly beside/behind (near the gimbal limit), help by turning directly toward the LOS (PN is slow at large angles)
            float off = Vector3.Angle(vel, r);
            if (off > 30f)
            {
                Vector3 lat = rHat - Vector3.Dot(rHat, vel.normalized) * vel.normalized;
                a += lat.normalized * (AvailableG * G) * Mathf.Clamp01((off - 30f) / 30f);
            }
            return a;
        }

        // ─────────────────────────────────────────────
        //  Seeker
        // ─────────────────────────────────────────────

        /// <summary>Updates the track point. true if there is information to guide on.</summary>
        bool UpdateSeeker(float dt)
        {
            bool got = false;
            Vector3 p = default, v = default;
            GuidanceSource src = GuidanceSource.None;

            switch (data.seeker)
            {
                case SeekerType.InfraRed:
                    got = IrSeek(out p, out v);
                    src = got ? GuidanceSource.Seeker : GuidanceSource.None;
                    break;
                case SeekerType.ActiveRadar:
                    if (pitbull)
                    {
                        if (seekerRadar.IsTracking) { got = true; p = seekerRadar.TrackPosition; v = seekerRadar.TrackVelocity; src = GuidanceSource.Seeker; NoteSeduction(seekerRadar); }
                        else TryReacquireRadar(dt);
                    }
                    else
                    {
                        got = DatalinkTrack(out p, out v);
                        if (got) { src = GuidanceSource.Datalink; NoteSeduction(datalink); }
                        Vector3 aim = got ? p : trackPos;
                        if (Vector3.Distance(transform.position, aim) <= data.pitbullDistance) GoActive();
                        if (pitbull && seekerRadar.IsTracking) { got = true; p = seekerRadar.TrackPosition; v = seekerRadar.TrackVelocity; src = GuidanceSource.Seeker; }
                    }
                    break;
                case SeekerType.CommandGuided:
                    got = DatalinkTrack(out p, out v);
                    if (got) { src = GuidanceSource.Datalink; NoteSeduction(datalink); }
                    else if (lastTrackTime > 0f && !lostRaised && time - lastTrackTime > 0.05f) LoseTarget();
                    break;
            }

            if (got)
            {
                if (havePrevTrackVel && dt > 0f) trackAcc = Vector3.Lerp(trackAcc, (v - prevTrackVel) / dt, 0.2f);
                prevTrackVel = v;
                havePrevTrackVel = true;
                trackPos = p;
                trackVel = v;
                lastTrackTime = time;
                Source = src;
                return true;
            }
            havePrevTrackVel = false;
            // memory tracking: extrapolate from last position + velocity
            if (time - lastTrackTime <= data.memoryTime && lastTrackTime > -1f)
            {
                trackPos += trackVel * dt;
                Source = GuidanceSource.Memory;
                return true;
            }
            Source = GuidanceSource.None;
            if (target != null && time >= data.guidanceDelay) LoseTarget();   // no guidance information → fly straight
            return false;
        }

        bool DatalinkTrack(out Vector3 p, out Vector3 v)
        {
            p = v = default;
            if (datalink == null || !datalink.isActiveAndEnabled || !datalink.IsTracking) return false;
            // datalink invalid if the platform switched to another target (a diversion to chaff is still followed)
            if (datalink.LockedTarget != null && datalink.LockedTarget != intended) return false;
            p = datalink.TrackPosition;
            v = datalink.TrackVelocity;
            return true;
        }

        /// <summary>Treats the target as lost if the radar track point moved to chaff.</summary>
        void NoteSeduction(RadarSensor r)
        {
            if (r != null && r.SeducedBy != null && r.LockedTarget == null) LoseTarget();
            else if (r != null && r.LockedTarget == intended && intended != null && target == null) { target = intended; lostRaised = false; }
        }

        void GoActive()
        {
            if (seekerRadar == null) return;
            if (!pitbull)
            {
                pitbull = true;
                seekerRadar.Emitting = true;
                if (faction == Faction.Enemy && intended != null && intended.kind == ContactKind.Player)
                    CombatLog.Post($"<color=#ff5544>MISSILE ACTIVE</color>  {data.displayName}");
            }
            if (Targetable.Valid(intended) && seekerRadar.Lock(intended)) { target = intended; lostRaised = false; }
            reacquireLeft = data.reacquireInterval;
        }

        void TryReacquireRadar(float dt)
        {
            reacquireLeft -= dt;
            if (reacquireLeft > 0f) return;
            reacquireLeft = data.reacquireInterval;
            if (Targetable.Valid(intended) && seekerRadar.Lock(intended)) { target = intended; lostRaised = false; }
        }

        void OnSeekerLost(Targetable lost, RadarLoss why)
        {
            if (lost != null && lost == intended) LoseTarget();
        }

        void LoseTarget()
        {
            target = null;
            if (lostRaised) return;
            lostRaised = true;
            RaiseTargetLost();
        }

        /// <summary>IR seeker: heat / distance² ≥ 1 and within gimbal · field of view. Probabilistic transfer when a flare enters the same view.</summary>
        bool IrSeek(out Vector3 p, out Vector3 v)
        {
            p = v = default;
            Vector3 me = transform.position;
            Vector3 fwd = vel.sqrMagnitude > 1e-4f ? vel.normalized : transform.forward;

            if (decoy != null)
            {
                if (decoy.Alive && decoy.HeatStrength > 0.05f && Vector3.Angle(fwd, decoy.Position - me) <= data.seekerGimbalDeg)
                {
                    p = decoy.Position;
                    v = decoy.Velocity;
                    return true;
                }
                decoy = null;   // flare burned out → look for the original target again
            }

            if (!Targetable.Valid(intended)) return false;
            float heat = IrIntensity(intended, me, fwd);
            if (heat < 1f)
            {
                if (target != null) LoseTarget();
                return false;
            }
            if (target == null && !lostRaised) target = intended;
            if (target == null && lostRaised && heat >= 1.2f) { target = intended; lostRaised = false; }   // reacquire

            // flare check
            var cms = Countermeasure.All;
            Vector3 toT = intended.Position - me;
            for (int i = 0; i < cms.Count; i++)
            {
                var c = cms[i];
                if (c.type != CountermeasureType.Flare || c.faction == faction || !c.Alive || rolledFlares.Contains(c)) continue;
                Vector3 toC = c.Position - me;
                if (Vector3.Angle(toT, toC) > data.flareGateDeg || Vector3.Angle(fwd, toC) > data.seekerGimbalDeg) continue;
                rolledFlares.Add(c);
                float distK = Sq(toT.magnitude / Mathf.Max(toC.magnitude, 1f));
                float fHeat = c.HeatStrength * distK;
                float tHeat = SignatureProfile.HeatOf(intended, me);
                float ratio = fHeat / (fHeat + tHeat);
                float aspect = Vector3.Angle(-intended.transform.forward, me - intended.Position);   // 0 = tail, 90 = side
                float chance = data.FlareChance(ratio, SignatureProfile.ThrottleOf(intended), aspect);
                LastFlareChance = chance;
                if (rng.NextDouble() < chance)
                {
                    decoy = c;
                    LoseTarget();
                    p = c.Position;
                    v = c.Velocity;
                    return true;
                }
            }
            p = intended.Position;
            v = intended.Velocity;
            return true;
        }

        /// <summary>Probability of the last flare check (diagnostics · tests, -1 if none yet).</summary>
        public float LastFlareChance { get; private set; } = -1f;

        /// <summary>IR signal strength (1 = the detection limit). 0 outside the field of view.</summary>
        public float IrIntensity(Targetable t, Vector3 me, Vector3 fwd)
        {
            Vector3 to = t.Position - me;
            float d = to.magnitude;
            if (Vector3.Angle(fwd, to) > data.seekerGimbalDeg) return 0f;
            if (!data.allAspect)
            {
                float rearAngle = Vector3.Angle(-t.transform.forward, -to);   // angle seen from the target's tail
                if (rearAngle > data.rearAspectHalfDeg) return 0f;
            }
            // if terrain blocks it, the heat is not visible either
            if (Physics.Linecast(me, t.Position, out var hit, TerrainMask, QueryTriggerInteraction.Ignore)
                && hit.collider.GetComponentInParent<Targetable>() != t) return 0f;
            float heat = SignatureProfile.HeatOf(t, me);
            return heat / Sq(Mathf.Max(d, 1f) / Mathf.Max(data.irLockRange, 1f));
        }

        // ─────────────────────────────────────────────
        //  Fuze · detonation
        // ─────────────────────────────────────────────

        bool Fuze(Vector3 from, Vector3 to, float dt, out Component victim, out float kHit)
        {
            victim = null;
            kHit = 0f;
            float best = float.MaxValue;
            var all = Targetable.All;
            for (int i = 0; i < all.Count; i++)
            {
                var t = all[i];
                if (t.faction == faction || !t.IsAlive || t.IsMissile) continue;
                Vector3 a = from - t.Position;
                if (a.sqrMagnitude > Sq(data.proximityRadius + (to - from).magnitude + t.Velocity.magnitude * dt + 5f)) continue;
                Vector3 ab = (to - (t.Position + t.Velocity * dt)) - a;
                float dmin = Ballistics.ClosestApproach(a, ab, out float k);
                // k < 1: the distance reached its minimum within this step and started growing = CPA passed
                if (dmin <= data.proximityRadius && k < 0.999f && dmin < best)
                {
                    best = dmin;
                    victim = t;
                    kHit = k;
                }
            }
            return victim != null;
        }

        public override void ShootDown()
        {
            if (Done) return;
            RaiseShotDown();
            Detonate(null, transform.position, false);
        }

        /// <param name="impact">true = direct hit (hit by the ray → full damage), false = proximity · self-destruct (scaled by distance).</param>
        void Detonate(Component hit, Vector3 at, bool impact)
        {
            if (Done) return;
            Done = true;
            // damage: all of it to the direct-hit target, hostile ships within the proximity radius scaled by distance (radius edge = edgeDamageFraction)
            IDamageable direct = impact && hit != null ? hit.GetComponentInParent<IDamageable>() : null;
            if (direct != null && direct.Faction != faction && direct.IsAlive) direct.TakeDamage(data.damage, "missile");
            else if (hit != null && hit.GetComponentInParent<IShootDown>() is IShootDown sd && !ReferenceEquals(sd, this)) sd.ShootDown();
            var all = Targetable.All;
            for (int i = all.Count - 1; i >= 0; i--)
            {
                var t = all[i];
                if (t == null || t.faction == faction || t.IsMissile || !t.IsAlive) continue;
                var dmg = t.GetComponent<IDamageable>();
                if (dmg == null || ReferenceEquals(dmg, direct) || !dmg.IsAlive) continue;
                float d = Vector3.Distance(at, t.Position);
                if (d <= data.proximityRadius) dmg.TakeDamage(data.damage * DamageFalloff(d), "missile");
            }

            RaiseDetonated(hit);
            if (self != null) self.NotifyDestroyed();
            if (exhaust != null) exhaust.Detach();   // smoke · trail stay in the sky
            CombatFx.Explosion(at, data.explosionColor, data.explosionScale, 0.5f);
            Destroy(gameObject);
        }

        float DamageFalloff(float d) => Mathf.Lerp(1f, data.edgeDamageFraction, Mathf.Clamp01(d / Mathf.Max(data.proximityRadius, 0.01f)));

        static float Sq(float x) => x * x;

        /// <summary>Terrain · obstacles (Default + World).</summary>
        public static int TerrainMask
        {
            get
            {
                int w = LayerMask.NameToLayer(CombatLayers.World);
                return 1 << 0 | (w >= 0 ? 1 << w : 0);
            }
        }

        void OnEnable() => FloatingOrigin.Shifted += OnOriginShift;
        void OnDisable() => FloatingOrigin.Shifted -= OnOriginShift;
        void OnOriginShift(Vector3 delta) => trackPos += delta;   // last track position (extrapolation reference)

        void OnDestroy()
        {
            if (seekerRadar != null) seekerRadar.LockLost -= OnSeekerLost;
        }
    }
}
