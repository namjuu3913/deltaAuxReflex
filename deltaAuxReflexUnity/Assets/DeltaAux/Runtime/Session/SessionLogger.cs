using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using DeltaAux.AI;
using DeltaAux.Audio;
using DeltaAux.Combat;
using DeltaAux.Flight;
using DeltaAux.Flight.Fbw;
using DeltaAux.Input;
using UnityEngine;
using UnityEngine.InputSystem;

namespace DeltaAux.Session
{
    /// <summary>
    /// Session recorder (Godot session/session_logger.gd) — puts numbers on "do BCI · gaze · NIL work together within one flight".
    /// 3 files per flight; **columns · event names · summary format are the same as the Godot version** (analysis scripts work as-is):
    ///   session_&lt;time&gt;_frames.csv   state samples at sampleHz (30)
    ///   session_&lt;time&gt;_events.csv   events (lock · launch · hit · damage · BIO · NIL · EEG · AI layer · sound …)
    ///   session_&lt;time&gt;_summary.txt  summary — overwritten every 10 s, final version on exit
    /// Coordinate conventions (differences from the Godot version):
    ///   x,y,z           Unity world (+Z = initial nose direction). In Godot, -Z is forward.
    ///   pilot_r* cmd_r* w_* rc_*  FBW core convention = same as Godot (pitch + nose up, yaw · roll + = left)
    ///   pilot_t* cmd_t* (sway +right, heave +up, surge +forward) — same
    ///   gaze_x,gaze_y   normalized screen (top is 0) — same
    /// Storage: in the editor, session_logs/ next to the project (same folder as the Godot version); in builds, persistentDataPath/session_logs.
    /// F11: prints the summary so far to the tactical log (Godot F9 — in Unity, F9 is HOTAS identification).
    /// </summary>
    [DefaultExecutionOrder(-60)]
    public sealed class SessionLogger : MonoBehaviour
    {
        public bool record = true;
        [Tooltip("Empty = default location (editor: session_logs/ next to the project). Tests use a temp folder")]
        public string overrideDir = "";
        public float sampleHz = 30f;
        [Tooltip("NIL responses below this confidence are counted as low confidence")]
        public float nilLowConfidence = 0.4f;

        public string DirPath { get; private set; } = "";
        public string Stamp { get; private set; } = "";

        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static readonly string[] WeaponNames = { "GUN", "RIFLE", "MISSILE", "CANNON" };

        ShipFlight ship;
        PlayerHull hull;
        ShipTargeting targeting;
        ShipWeapons weapons;
        FlyByWire fbw;
        TacticalAssistBridge bridge;
        NilLink nil;
        BCIStateReceiver eeg;
        GazeTracker gaze;
        StreamWriter frames, events;
        float t0;
        float sampleLeft, flushLeft = 1f, summaryLeft = 10f;

        // ── Aggregates ──
        bool lockHeldPrev;
        float lockModeStart = -1f;
        readonly Dictionary<string, List<float>> lockTimes = new Dictionary<string, List<float>> { ["gaze"] = new List<float>(), ["rightclick"] = new List<float>() };
        int gazeFrames, gazeSignalFrames;
        readonly List<float> nilRtts = new List<float>();
        int nilLow, nilFail, nilSent;
        readonly Dictionary<string, int> nilManeuvers = new Dictionary<string, int>();
        readonly Dictionary<string, float> bioTime = new Dictionary<string, float> { ["CALM"] = 0f, ["FOCUS"] = 0f, ["PANIC"] = 0f };
        float warnTime, warnPanicTime, warnStart = -1f;
        readonly List<float> warnToPanic = new List<float>();
        readonly int[] shots = new int[ShipWeapons.WeaponCount];
        int hits, kills, meleeSwings, meleeHits, missilesFired, intercepts, hitsTaken;
        float damageTaken;
        readonly Dictionary<string, float> damageBy = new Dictionary<string, float> { ["hit"] = 0f, ["impact"] = 0f };
        float trackSq;
        int trackN, satFrames, fbwFrames, physicsFrames;
        readonly List<float> holdErr = new List<float>();
        int aiFrames, aiOverrideFrames, evades;
        readonly Dictionary<string, int> assists = new Dictionary<string, int>();
        int avoidCount, impacts, impactsDamaging, impactsWhileAvoid;
        float avoidTime, avoidMinDist = float.PositiveInfinity;
        readonly List<float> impactSpeeds = new List<float>();
        int spawned, engageEvents, enemyMissiles;
        readonly HashSet<EnemyBot> engagedNow = new HashSet<EnemyBot>();
        int tacAnswered, tacEvades, tacBreaks;
        readonly List<float> tacRtts = new List<float>(), tacProbs = new List<float>();
        sealed class MissileRec { public bool ai; public string outcome = ""; }
        readonly Dictionary<MissileBase, MissileRec> missiles = new Dictionary<MissileBase, MissileRec>();
        readonly Dictionary<string, int> outcomes = new Dictionary<string, int>(), outcomesAi = new Dictionary<string, int>();
        readonly HashSet<Targetable> hooked = new HashSet<Targetable>();

        float Now => Time.realtimeSinceStartup - t0;

        void Awake()
        {
            ship = GetComponent<ShipFlight>();
            hull = GetComponent<PlayerHull>();
            targeting = GetComponent<ShipTargeting>();
            weapons = GetComponent<ShipWeapons>();
            fbw = GetComponent<FlyByWire>();
            bridge = GetComponent<TacticalAssistBridge>();
            nil = GetComponent<NilLink>();
            eeg = GetComponent<BCIStateReceiver>();
            gaze = GetComponent<GazeTracker>();
        }

        void Start()
        {
            if (!record) { enabled = false; return; }
            Open();
            Hook();
            Debug.Log($"[SessionLogger] Recording → {Path.Combine(DirPath, $"session_{Stamp}_*.csv")}");
            CombatLog.Post($"<color=#8a929c>SESSION LOG {Stamp}</color>");
        }

        void Open()
        {
            DirPath = !string.IsNullOrEmpty(overrideDir) ? overrideDir : Application.isEditor
                ? Path.GetFullPath(Path.Combine(Application.dataPath, "..", "..", "session_logs"))
                : Path.Combine(Application.persistentDataPath, "session_logs");
            Directory.CreateDirectory(DirPath);
            Stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", Inv);
            frames = new StreamWriter(Path.Combine(DirPath, $"session_{Stamp}_frames.csv"), false, new UTF8Encoding(false));
            events = new StreamWriter(Path.Combine(DirPath, $"session_{Stamp}_events.csv"), false, new UTF8Encoding(false));
            frames.WriteLine("t,x,y,z,speed,alt,hull,bio,valence,arousal,dominance,boosting,weapon," +
                "gaze_held,gaze_signal,gaze_x,gaze_y,gaze_snapped,lock_target,lock_dist,lock_source,incoming_missiles,enemies," +
                "fbw,ai_authority,ai_task," +
                "pilot_rp,pilot_ry,pilot_rr,pilot_tx,pilot_ty,pilot_tz,cmd_rp,cmd_ry,cmd_rr,cmd_tx,cmd_ty,cmd_tz," +
                "w_p,w_y,w_r,rc_p,rc_y,rc_r,att_err_deg,fbw_sat,avoid_danger,avoid_dist,nil_online,engaged_enemies," +
                "eeg_online,eeg_panic,eeg_relax,eeg_load,eeg_label,eeg_calibrated,eeg_gated,eeg_override");
            events.WriteLine("t,type,a,b,c");
            t0 = Time.realtimeSinceStartup;
            // Unix time at t=0 → aligns with external recordings (OpenBCI · passive_bci csv)
            Event("clock", (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0).ToString("F6", Inv), "unix_time_at_t0");
        }

        void Event(string type, object a = null, object b = null, object c = null)
        {
            if (events == null) return;
            events.WriteLine($"{F3(Now)},{type},{Csv(a)},{Csv(b)},{Csv(c)}");
        }

        static string Csv(object o)
        {
            string s = o switch { null => "", float f => f.ToString(Inv), double d => d.ToString(Inv), _ => Convert.ToString(o, Inv) };
            if (s.IndexOfAny(new[] { ',', '"', '\n' }) >= 0) return "\"" + s.Replace("\"", "\"\"") + "\"";
            return s;
        }

        static string F1(float v) => v.ToString("0.0", Inv);
        static string F2(float v) => v.ToString("0.00", Inv);
        static string F3(float v) => v.ToString("0.000", Inv);
        static string F4(float v) => v.ToString("0.0000", Inv);
        static string Name(Targetable t) => Targetable.Valid(t) ? t.Designation : "-";
        static string BioName(BioState b) => b.ToString().ToUpperInvariant();

        // ─────────────────────────────────────────────
        //  Hookup
        // ─────────────────────────────────────────────
        void Hook()
        {
            if (targeting != null)
            {
                targeting.TargetLocked += OnLocked;
                targeting.TargetUnlocked += () => Event("unlock");
            }
            if (weapons != null)
            {
                // the Vulcan fires several rounds per step → count every round, but one event line per step (with the round count)
                weapons.RoundsFired += (w, n) => { shots[(int)w] += n; Event("shot", WeaponNames[(int)w], n.ToString(Inv)); };
                weapons.MeleeSwung += lunge => { meleeSwings++; Event("melee", lunge ? "lunge" : "swing"); };
                weapons.MeleeHit += t => { meleeHits++; Event("hit", Name(t), "sword"); };
                weapons.MissileFired += m => { missilesFired++; Event("missile_fired", Name(m != null ? m.target : null)); };
            }
            BulletSystem.Instance.Hit += (d, source) =>
            {
                if (d.Faction != Faction.Enemy) return;
                hits++;
                Event("hit", Name((d as Component)?.GetComponent<Targetable>()));
            };
            if (hull != null)
            {
                hull.Damaged += OnDamaged;
                hull.Impacted += OnImpact;
            }
            ship.BioStateChanged += OnBio;
            ship.AiOverrodePilot += basis => Event("ai_override_pilot", basis);
            if (nil != null)
            {
                nil.CommandReceived += OnNil;
                nil.CommandFailed += (id, reason) => { nilFail++; Event("nil_fail", id, reason); };
                nil.CommandSent += (id, text) => { nilSent++; Event("nil_sent", id, text); };
            }
            if (eeg != null)
            {
                eeg.LinkChanged += on => Event("eeg_link", on ? "on" : "lost");
                eeg.LabelChanged += l => Event("eeg_label", l, F2(eeg.Panic), F2(eeg.Load));
                eeg.OverrideChanged += (on, why) => Event("eeg_override", on ? "eligible" : "off", why);
            }
            var layers = GetComponent<OverrideLayers>();
            if (layers != null) layers.LayerEvent += (layer, on, why) => Event("ai_layer", layer, on ? "on" : "off", why);
            var prio = GetComponent<TargetPriority>();
            if (prio != null)
            {
                prio.PriorityRequested += (n, via) => Event("ai_priority_ask", n, via);
                prio.LlmExchanged += x =>
                {
                    Event("ai_llm", x.ms.ToString("0", Inv), x.status, x.response);
                    Event("ai_llm_prompt", x.prompt);
                };
                prio.PriorityReady += (r, s, src) =>
                {
                    var parts = new List<string>();
                    for (int i = 0; i < r.Count; i++) parts.Add($"{Name(r[i])}={F2(s[i])}");
                    Event("ai_priority", src, string.Join(" ", parts),
                        $"missile_weapon={(weapons != null && weapons.Current == Weapon.Missile ? "True" : "False")} reason={prio.Reason}");
                };
                prio.MissileLocksApplied += (n, src) => Event("ai_missile_lock", n, src,
                    string.Join(" ", targeting != null ? targeting.MissileLocks.Select(Name) : Enumerable.Empty<string>()));
            }
            var sfx = GetComponent<CockpitAudio>();
            if (sfx != null) sfx.SoundPlayed += (id, cat) => Event("sound", id, cat);
            var fbwModes = GetComponent<DeltaAux.Flight.FbwModeController>();
            if (fbwModes != null)
            {
                fbwModes.OnGroundSkimChanged += on => Event("skim", on ? "on" : "off", F1(fbwModes.GroundAltitude));   // altitude above ground (m)
                fbwModes.OnGCASActivated += d => Event("gcas", F1(d));
            }
            if (bridge != null)
            {
                bridge.EvadeStarted += src => { evades++; Event("ai_evade_start", src, bridge.TaskLabel); };
                bridge.EvadeEnded += () => Event("ai_evade_end");
                bridge.AssistReceived += (src, label) =>
                {
                    string k = $"{src}:{label}";
                    assists.TryGetValue(k, out int n);
                    assists[k] = n + 1;
                    Event("ai_assist", src, label);
                };
                bridge.AvoidStarted += d => { avoidCount++; Event("avoid_start", F1(d)); };
                bridge.AvoidEnded += () => Event("avoid_end");
            }
            var advisor = GetComponent<ThreatAdvisor>();
            if (advisor != null)
            {
                advisor.Decision += OnTactical;
                advisor.BreakExecuted += i =>
                {
                    if (i.executed) tacBreaks++;
                    Event("ai_break", i.executed ? "executed" : "skipped_" + i.reason, $"{F1(i.dist)} m", $"armed_by={i.armedBy} basis={i.basis}");
                };
            }
            if (gaze != null) gaze.SignalChanged += on => { if (gaze.Held) Event("gaze_signal", on ? "on" : "lost"); };
            foreach (var sp in FindObjectsByType<EnemySpawner>(FindObjectsSortMode.None))
                sp.Spawned += list =>
                {
                    foreach (var e in list)
                    {
                        if (e == null) continue;
                        spawned++;
                        var p = FloatingOrigin.ToTrue(e.transform.position);   // logs stay in one coordinate frame even when the world shifts
                        Event("spawn", Name(e.GetComponent<Targetable>()), $"{p.x:0} {p.y:0} {p.z:0}".Replace(',', '.'));
                    }
                };
            // enemies placed directly in the scene (excluding those made by the spawner)
            foreach (var e in FindObjectsByType<EnemyBot>(FindObjectsSortMode.None))
            {
                if (e.GetComponentInParent<EnemySpawner>() != null) continue;
                spawned++;
                var p = FloatingOrigin.ToTrue(e.transform.position);
                Event("spawn", Name(e.GetComponent<Targetable>()), $"{p.x:0} {p.y:0} {p.z:0}".Replace(',', '.'), "placed");
            }
        }

        /// <summary>Hooks up newly created enemies · missiles (the Godot node_added slot).</summary>
        void HookNewTargets()
        {
            foreach (var t in Targetable.All)
            {
                if (t.faction != Faction.Enemy || !hooked.Add(t)) continue;
                var bot = t.GetComponent<EnemyBot>();
                if (bot != null)
                {
                    bot.DestroyedEvent += b => { kills++; engagedNow.Remove(b); Event("kill", Name(t)); };
                    bot.EngagementChanged += OnEngagement;
                    if (bot is EnemyLauncher l) l.MissileLaunched += _ => { enemyMissiles++; Event("enemy_missile", Name(t)); };
                }
                var m = t.Missile;
                if (m == null) continue;
                m.ShotDown += _ => { intercepts++; Event("intercept", Name(t)); };
                if (m.target != null && m.target.transform == transform)
                {
                    missiles[m] = new MissileRec();
                    m.Detonated += (mm, hit) => Outcome(mm, hit != null && hit.GetComponentInParent<PlayerHull>() == hull ? "hit" : "detonated_elsewhere");
                    m.TargetLost += mm => Outcome(mm, "evaded");
                    m.ShotDown += mm => Outcome(mm, "shot_down");
                }
            }
            hooked.RemoveWhere(x => x == null);
        }

        // ─────────────────────────────────────────────
        //  Periodic samples + aggregation (physics step)
        // ─────────────────────────────────────────────
        void FixedUpdate()
        {
            if (frames == null) return;
            float dt = Time.fixedDeltaTime;
            float t = Now;
            physicsFrames++;
            HookNewTargets();
            bool held = targeting != null && targeting.LockHeld;
            bool heldNow = held || (ship.Command.lockOn) || (targeting != null && targeting.IsGazeAiming);
            if (heldNow && !lockHeldPrev) lockModeStart = t;   // runs before lock handling (ShipTargeting) (-60)
            lockHeldPrev = heldNow;

            string bio = BioName(ship.Bio);
            bioTime[bio] += dt;
            int incoming = Incoming();
            if (incoming > 0)
            {
                warnTime += dt;
                if (bio == "PANIC") warnPanicTime += dt;
                if (warnStart < 0f) warnStart = t;
            }
            else warnStart = -1f;

            bool gHeld = gaze != null && gaze.Held, gSig = gaze != null && gaze.HasSignal;
            if (gHeld)
            {
                gazeFrames++;
                if (gSig) gazeSignalFrames++;
            }

            AccumulateFbwAi(dt);

            sampleLeft -= dt;
            if (sampleLeft <= 0f)
            {
                sampleLeft += 1f / sampleHz;
                WriteFrame(t, bio, gHeld, gSig, incoming);
            }
            flushLeft -= dt;
            if (flushLeft <= 0f)
            {
                flushLeft = 1f;
                frames.Flush();
                events.Flush();
            }
            summaryLeft -= dt;
            if (summaryLeft <= 0f)
            {
                summaryLeft = 10f;
                WriteSummary();   // so a recent summary remains even if killed
            }
        }

        void Update()
        {
            if (frames == null || !DeltaAux.Input.KeyBindings.Pressed(DeltaAux.Input.KeyBindings.SessionSummary)) return;
            var s = Summary();
            Debug.Log(s);
            foreach (var line in s.Split('\n').Take(6)) CombatLog.Post($"<color=#8a929c>{line}</color>");
        }

        int Incoming() => targeting != null ? targeting.IncomingCount() : 0;

        void WriteFrame(float t, string bio, bool gHeld, bool gSig, int incoming)
        {
            var p = FloatingOrigin.ToTrue(transform.position);   // logged = true coordinates (independent of Floating Origin shifts)
            var lockT = targeting != null && Targetable.Valid(targeting.LockTarget) ? targeting.LockTarget : null;
            float gx = -1f, gy = -1f;
            if (gaze != null && gaze.IsActive)
            {
                gx = gaze.GazeViewport.x;
                gy = 1f - gaze.GazeViewport.y;   // Godot convention: top is 0
            }
            int enemies = Targetable.All.Count(x => x.IsEnemyShip && x.IsAlive);
            var sb = new StringBuilder(512);
            sb.Append(F3(t)).Append(',').Append(F2(p.x)).Append(',').Append(F2(p.y)).Append(',').Append(F2(p.z)).Append(',')
              .Append(F2(ship.Speed)).Append(",,")   // alt: no terrain
              .Append(F1(hull != null ? hull.Hull : 100f)).Append(',').Append(bio).Append(',')
              .Append(F3(ship.bioVad.x)).Append(',').Append(F3(ship.bioVad.y)).Append(',').Append(F3(ship.bioVad.z)).Append(',')
              .Append(ship.IsBoosting ? 1 : 0).Append(',').Append(weapons != null ? (int)weapons.Current : 0).Append(',')
              .Append(gHeld ? 1 : 0).Append(',').Append(gSig ? 1 : 0).Append(',').Append(F4(gx)).Append(',').Append(F4(gy)).Append(',')
              .Append(gaze != null && gaze.IsSnapped ? 1 : 0).Append(',')
              .Append(Name(lockT)).Append(',').Append(lockT != null ? F1(Vector3.Distance(transform.position, lockT.Position)) : "").Append(',')
              .Append(lockT != null ? targeting.LastLockSource : "").Append(',').Append(incoming).Append(',').Append(enemies).Append(',')
              .Append(fbw != null ? fbw.Status : "MANUAL").Append(',').Append(F3(bridge != null ? bridge.EffectiveAuthority : 0f)).Append(',')
              .Append(Csv(bridge != null ? bridge.TaskLabel : "")).Append(',')
              .Append(FbwColumns()).Append(',').Append(EegColumns());
            frames.WriteLine(sb.ToString());
        }

        /// <summary>Semantic rotation → Godot/core convention (yaw · roll + = left).</summary>
        static Vector3 ToCoreRot(Vector3 r) => new Vector3(r.x, -r.y, -r.z);

        string FbwColumns()
        {
            Vector3 pr = bridge != null ? ToCoreRot(bridge.PilotRotate) : ToCoreRot(ship.Command.Rotation);
            Vector3 pt = bridge != null ? bridge.PilotTranslate : ship.Command.Translation;
            Vector3 cr = fbw != null ? ToCoreRot(fbw.TargetRotate) : Vector3.zero;
            Vector3 ct = fbw != null ? fbw.TargetTranslate : Vector3.zero;
            Vector3 w = Body(FbwFrame.AxialToCore(Quaternion.Inverse(transform.rotation) * ship.Body.angularVelocity));
            Vector3 rc = Vector3.zero;
            float att = 0f;
            int sat = 0;
            if (fbw != null && fbw.IsActive)
            {
                var o = fbw.LastOutput;
                rc = Body(o.rate_cmd);
                att = o.holding ? Body(o.attitude_error).magnitude * Mathf.Rad2Deg : 0f;
                sat = o.saturated ? 1 : 0;
            }
            float ad = bridge != null ? bridge.AvoidDanger : 0f;
            string adist = bridge != null && !float.IsInfinity(bridge.AvoidDistance) ? F1(bridge.AvoidDistance) : "";
            return string.Join(",", F3(pr.x), F3(pr.y), F3(pr.z), F3(pt.x), F3(pt.y), F3(pt.z), F3(cr.x), F3(cr.y), F3(cr.z),
                F3(ct.x), F3(ct.y), F3(ct.z), F3(w.x), F3(w.y), F3(w.z), F3(rc.x), F3(rc.y), F3(rc.z), F3(att), sat.ToString(Inv),
                F3(ad), adist, (nil != null && nil.Online ? 1 : 0).ToString(Inv), engagedNow.Count.ToString(Inv));
        }

        static Vector3 Body(Vec3 v) => new Vector3(v.x, v.y, v.z);

        string EegColumns()
        {
            if (eeg == null || !eeg.Online) return "0,,,,,,,";
            return $"1,{F3(eeg.Panic)},{F3(eeg.Relax)},{F3(eeg.Load)},{eeg.Label},{(eeg.Calibrated ? 1 : 0)},{(eeg.Gated ? 1 : 0)},{(eeg.OverrideEligible ? 1 : 0)}";
        }

        void AccumulateFbwAi(float dt)
        {
            if (fbw != null && fbw.IsActive)
            {
                fbwFrames++;
                var o = fbw.LastOutput;
                if (o.saturated) satFrames++;
                Vector3 w = Body(FbwFrame.AxialToCore(Quaternion.Inverse(transform.rotation) * ship.Body.angularVelocity));
                Vector3 rc = Body(o.rate_cmd);
                if (fbw.TargetRotate.magnitude > 0.05f)
                {
                    trackSq += (rc - w).sqrMagnitude;
                    trackN++;
                }
                if (o.holding && physicsFrames % 2 == 0) holdErr.Add(Body(o.attitude_error).magnitude * Mathf.Rad2Deg);
            }
            if (bridge == null) return;
            if (bridge.IsEvading && bridge.TaskLabel == "AUTO_EVADE")
                foreach (var r in missiles.Values) if (r.outcome == "") r.ai = true;
            if (bridge.EffectiveAuthority > 0.01f)
            {
                aiFrames++;
                bool pilotActive = false;
                for (int i = 0; i < 3; i++)
                    if (Mathf.Abs(bridge.PilotRotate[i]) > bridge.pilotDeadzone || Mathf.Abs(bridge.PilotTranslate[i]) > bridge.pilotDeadzone) pilotActive = true;
                if (pilotActive) aiOverrideFrames++;
            }
            if (bridge.AvoidDanger > 0f)
            {
                avoidTime += dt;
                avoidMinDist = Mathf.Min(avoidMinDist, bridge.AvoidDistance);
            }
        }

        // ─────────────────────────────────────────────
        //  Events
        // ─────────────────────────────────────────────
        void OnLocked(Targetable target)
        {
            float t = Now;
            string src = targeting.LastLockSource;
            float dt = lockModeStart >= 0f ? t - lockModeStart : -1f;
            if (dt >= 0f && lockTimes.TryGetValue(src, out var list)) list.Add(dt);
            lockModeStart = t;   // the next lock (target switch) counts from here
            Event("lock", Name(target), src, F3(dt));
        }

        void OnDamaged(float a, string source)
        {
            string src = source == "impact" ? "impact" : "hit";
            damageTaken += a;
            hitsTaken++;
            damageBy[src] += a;
            Event("damaged", F1(a), (hull != null ? hull.Hull : 0f).ToString("0", Inv), src);
        }

        void OnImpact(float dv, bool damaging)
        {
            if (dv < 3f) return;   // ignore very light contact
            impacts++;
            impactSpeeds.Add(dv);
            if (damaging) impactsDamaging++;
            bool avoiding = bridge != null && bridge.AvoidDanger > 0f;
            if (avoiding) impactsWhileAvoid++;
            Event("impact", F1(dv), damaging ? "damage" : "touch", avoiding ? "avoid_active" : "");
            if (hull != null) Event("impact_with", hull.LastImpactWith);   // what was hit (separate, keeping the column format)
        }

        void OnBio(BioState now, BioState old)
        {
            Event("bio", BioName(old), BioName(now));
            if (now == BioState.Panic && warnStart >= 0f) warnToPanic.Add(Now - warnStart);
        }

        void OnNil(NilCommand cmd)
        {
            if (cmd.set != "pilot") return;   // automatic tactical queries are handled in OnTactical
            nilRtts.Add(cmd.rttMs);
            string man = cmd.Choice("maneuver", "?");
            nilManeuvers.TryGetValue(man, out int n);
            nilManeuvers[man] = n + 1;
            float conf = cmd.Value("maneuver.confidence");
            if (conf < nilLowConfidence) nilLow++;
            Event("nil", cmd.text, man, $"conf={F2(conf)} rtt={F1(cmd.rttMs)}");
        }

        void OnEngagement(EnemyBot bot, bool now)
        {
            if (now) { engagedNow.Add(bot); engageEvents++; }
            else engagedNow.Remove(bot);
            Event(now ? "engage" : "disengage", Name(bot.GetComponent<Targetable>()), Vector3.Distance(transform.position, bot.transform.position).ToString("0", Inv));
        }

        void Outcome(MissileBase m, string outcome)
        {
            if (!missiles.TryGetValue(m, out var rec) || rec.outcome != "") return;   // first outcome only
            rec.outcome = outcome;
            outcomes.TryGetValue(outcome, out int n);
            outcomes[outcome] = n + 1;
            if (rec.ai)
            {
                outcomesAi.TryGetValue(outcome, out int na);
                outcomesAi[outcome] = na + 1;
            }
            Event("missile_result", outcome, rec.ai ? "ai_evade" : "");
        }

        void OnTactical(ThreatDecision info)
        {
            tacAnswered++;
            tacRtts.Add(info.rttMs);
            tacProbs.Add(info.evadeProb);
            if (info.evade)
            {
                tacEvades++;
                if (info.missile != null && missiles.TryGetValue(info.missile, out var rec) && rec.outcome == "") rec.ai = true;   // AI auto-evade decided for this missile
            }
            Event("ai_tactical", info.evade ? "evade" : "hold", $"p={F2(info.evadeProb)} ttc={F1(info.ttc)}", info.text);
        }

        // ─────────────────────────────────────────────
        //  Summary (same format as Godot)
        // ─────────────────────────────────────────────
        static string Stat(List<float> arr, string unit = "", float scale = 1f)
        {
            if (arr.Count == 0) return "-";
            var a = arr.OrderBy(x => x).ToList();
            float med = a[a.Count / 2], p90 = a[Mathf.Min((int)(a.Count * 0.9f), a.Count - 1)];
            return $"n={a.Count} median {F2(med * scale)}{unit} p90 {F2(p90 * scale)}{unit}";
        }

        static string Dict<T>(Dictionary<string, T> d) => "{" + string.Join(", ", d.Select(kv => $"\"{kv.Key}\": {Convert.ToString(kv.Value, Inv)}")) + "}";

        public string Summary()
        {
            float dur = Now, hz = 1f / Time.fixedDeltaTime;
            int shotSum = shots[0] + shots[1] + shots[(int)Weapon.Cannon];
            float bioTotal = Mathf.Max(bioTime["CALM"] + bioTime["FOCUS"] + bioTime["PANIC"], 1e-6f);
            var lines = new[]
            {
                $"=== SESSION {Stamp}  ({dur:0} s) ===",
                $"LOCK  gaze: {Stat(lockTimes["gaze"], "s")} | right-click: {Stat(lockTimes["rightclick"], "s")}  (time from lock mode start / previous lock to lock)",
                $"GAZE  button held {gazeFrames / hz:0.0} s, signal present {100f * gazeSignalFrames / Mathf.Max(gazeFrames, 1):0}%",
                $"NIL   {Stat(nilRtts, "ms")}, low confidence {nilLow}, failed {nilFail}",
                $"BIO   CALM {100 * bioTime["CALM"] / bioTotal:0}%  FOCUS {100 * bioTime["FOCUS"] / bioTotal:0}%  PANIC {100 * bioTime["PANIC"] / bioTotal:0}% | missile warning {warnTime:0.0} s, PANIC during warning {100f * warnPanicTime / Mathf.Max(warnTime, 1e-6f):0}%, warning->PANIC {Stat(warnToPanic, "s")}",
                $"WEAPON shots {shotSum} (gun {shots[0]}, rifle {shots[1]}, cannon {shots[(int)Weapon.Cannon]}), hits {hits} ({100f * hits / Mathf.Max(shotSum, 1):0}%), kills {kills}, missiles fired {missilesFired}, enemy missiles shot down {intercepts}",
                $"MELEE swings {meleeSwings}, hits {meleeHits}",
                $"HULL  hits taken {hitsTaken}, damage {damageTaken:0} (weapons {damageBy["hit"]:0}, collisions {damageBy["impact"]:0})",
                $"FBW   active {100f * fbwFrames / Mathf.Max(dur * hz, 1f):0}% of time | rate tracking RMS {Mathf.Sqrt(trackSq / Mathf.Max(trackN, 1)):0.000} rad/s while maneuvering | attitude hold error {Stat(holdErr, " deg")} | torque saturated {100f * satFrames / Mathf.Max(fbwFrames, 1):0.0}%",
                $"AVOID activations {avoidCount}, active {avoidTime:0.0} s, closest obstacle {(float.IsInfinity(avoidMinDist) ? "-" : $"{avoidMinDist:0.0} m")} | impacts {impacts} (damaging {impactsDamaging}, during avoid {impactsWhileAvoid}) speed {Stat(impactSpeeds, " m/s")}",
                $"NIL   sent {nilSent}, answered {nilRtts.Count}, maneuvers {Dict(nilManeuvers)}",
                $"AI    assists {Dict(assists)}, evade overrides {evades}, AI active {aiFrames / hz:0.0} s, pilot overrode during AI {100f * aiOverrideFrames / Mathf.Max(aiFrames, 1):0}%",
                $"ENEMY launchers spawned {spawned}, engagements {engageEvents}, engaged now {engagedNow.Count}, enemy missiles launched {enemyMissiles}",
                $"TACTICAL AI queries answered {tacAnswered}, evade decisions {tacEvades}, last-moment breaks {tacBreaks}, evade prob {Stat(tacProbs)}, latency {Stat(tacRtts, "ms")}",
                $"MISSILES at us {missiles.Count} -> {Dict(outcomes)} | with AI auto-evade -> {Dict(outcomesAi)}",
            };
            return string.Join("\n", lines);
        }

        string WriteSummary()
        {
            var s = Summary();
            try { File.WriteAllText(Path.Combine(DirPath, $"session_{Stamp}_summary.txt"), s + "\n", new UTF8Encoding(false)); }
            catch (IOException) { /* retry next cycle */ }
            return s;
        }

        void OnDestroy()
        {
            if (frames == null) return;
            Debug.Log(WriteSummary());
            Event("end");
            frames.Dispose();
            events.Dispose();
            frames = events = null;
        }
    }
}
