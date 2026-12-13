using System;
using System.Collections.Generic;
using DeltaAux.AI;
using DeltaAux.Combat;
using DeltaAux.Flight;
using UnityEngine;

namespace DeltaAux.Audio
{
    /// <summary>
    /// Cockpit synthesized sound effects — warning tones · detection tones (same as Godot audio/cockpit_audio.gd. Waveforms are generated at startup without audio files).
    ///
    ///   warning                                  detect
    ///   msl_launch  new enemy missile inbound     contact       new enemy detected (IRST) / reacquired
    ///   msl_warn    enemy missile approaching     contact_lost  lost a previously visible enemy
    ///               (repeats, faster/higher closer) lock          gun · rifle lock
    ///   lock_warn   enemy launcher · AAA radar aiming at me (repeats)
    ///   near_miss   AAA round passing close (shockwave 'crack')
    ///   pull_up     low altitude (repeats — once there's terrain)  msl_lock   missile lock added (pitch rises with each)
    ///   avoid       obstacle collision avoidance intervening       msl_full   missile locks full (6/6)
    ///   hit         hit · collision damage                         msl_unlock missile lock removed (silent when removed by a kill)
    ///   hull_low    hull low (repeats)                             gaze_tick  gaze lock candidate changed
    ///   ai_override AI starts intervening in control               nil        NIL response (pilot commands only)
    ///                                                              priority   AI priority result arrived
    /// For experiments: sounds actually played → SoundPlayed → session log "sound". Repeating tones log start/end only ("msl_warn start"/"stop").
    /// Sounds in a disabled category are neither played nor logged (for comparing against the no-sound condition).
    ///
    /// Voice (pre-generated TTS — Resources/Voice/vo_&lt;id&gt;, edge_bridge/gen_warning_voice.py):
    ///   Tone first, the voice after that tone ends. Repeating warnings speak only once when they start. One line at a time,
    ///   highest priority first (0 is highest). Priorities 0~1 cut off a lower priority voice that is speaking.
    ///   A late warning is wrong information, so it's dropped once voiceExpire seconds pass after the request. Each voice id has its own cooldown.
    ///     0 msl_launch (SAM missile → threat_sam, MANPADS → threat_manpads)
    ///     1 pull_up   2 lock_warn   3 hull_low   4 evasive (PANIC evasion) · ai_override
    ///     5 threat_aaa (AAA detected) · flare · chaff · link_lost · link_restored (NIL · BCI)
    ///     6 msl_full · priority · layer1~3 · barebone
    ///   Logged as SoundPlayed("vo_&lt;id&gt;", "voice"). Turning off sfxVoiceEnabled gives the beeps-only condition.
    /// </summary>
    public sealed class CockpitAudio : MonoBehaviour
    {
        public const string Warning = "warning", Detect = "detect", Voice = "voice";
        public const string VoiceFolder = "Voice/vo_";
        const int Rate = 22050;

        [Header("Sound")]
        public bool sfxEnabled = true;
        public bool sfxWarningEnabled = true;
        public bool sfxDetectEnabled = true;
        [Range(-40f, 6f)] public float sfxWarningVolumeDb = -6f;
        [Range(-40f, 6f)] public float sfxDetectVolumeDb = -12f;
        [Tooltip("Missile warning beeps slowest at this distance (m)")]
        public float sfxMissileFar = 1500f;
        [Tooltip("hull_low repeats below this hull fraction")]
        public float sfxHullLowRatio = 0.3f;
        [Tooltip("contact_lost when a visible enemy is unseen for this long (s) or more")]
        public float sfxContactLostDelay = 1.5f;
        [Tooltip("Also attach weapon · hit · explosion sounds (CombatAudio) and ambience (AmbientAudio) if missing")]
        public bool addCombatAndAmbient = true;

        [Header("Voice")]
        public bool sfxVoiceEnabled = true;
        [Range(-40f, 6f)] public float sfxVoiceVolumeDb = -2f;
        [Tooltip("Delay from the end of the tone until the voice (s)")]
        public float voiceGap = 0.05f;
        [Tooltip("Drop voices that couldn't play within this time (s) of the request (a late warning is wrong information)")]
        public float voiceExpire = 2.5f;
        [Tooltip("No mode · layer · link voices for this long (s) after game start (avoids announcing initial settings)")]
        public float voiceStartupQuiet = 2f;

        /// <summary>(sound id, category)</summary>
        public event Action<string, string> SoundPlayed;

        /// <summary>Height-above-ground warning (filled by the map side once there's terrain).</summary>
        public Func<bool> PullUpProvider { get; set; }

        readonly Dictionary<string, (AudioClip clip, string cat)> sounds = new Dictionary<string, (AudioClip, string)>();
        readonly List<AudioSource> pool = new List<AudioSource>();
        readonly Dictionary<string, float> loops = new Dictionary<string, float>();
        HashSet<Targetable> knownMissiles = new HashSet<Targetable>();
        readonly Dictionary<Targetable, float> contactSeen = new Dictionary<Targetable, float>();
        readonly HashSet<Targetable> contactLost = new HashSet<Targetable>();
        List<Targetable> mslLocks = new List<Targetable>();
        Targetable gazeCand;
        bool aiOn;
        float time;

        ShipFlight ship;
        PlayerHull hull;
        ShipTargeting targeting;
        ShipWeapons weapons;
        TacticalAssistBridge bridge;

        void Awake()
        {
            ship = GetComponent<ShipFlight>();
            hull = GetComponent<PlayerHull>();
            targeting = GetComponent<ShipTargeting>();
            weapons = GetComponent<ShipWeapons>();
            bridge = GetComponent<TacticalAssistBridge>();
            BuildSounds();
            if (addCombatAndAmbient)
            {
                if (GetComponent<CombatAudio>() == null) gameObject.AddComponent<CombatAudio>();
                if (GetComponent<AmbientAudio>() == null) gameObject.AddComponent<AmbientAudio>();
            }
            for (int i = 0; i < 10; i++)
            {
                var src = gameObject.AddComponent<AudioSource>();
                src.playOnAwake = false;
                src.spatialBlend = 0f;
                pool.Add(src);
            }
            if (hull != null) hull.Damaged += (_, __) => Play("hit");   // both missile hits · collision damage
            if (targeting != null) targeting.TargetLocked += _ => Play("lock");
            if (targeting != null) targeting.MissileLockAdded += _ => Play("lock");   // missile lock added via gaze + lock button
            if (bridge != null) bridge.AvoidStarted += _ => Play("avoid");
            var prio = GetComponent<TargetPriority>();
            if (prio != null) prio.PriorityReady += (r, s, src) => { if (r.Count > 0) Play("priority"); };
            SpaagSite.NearMissed += OnNearMiss;
            var nil = GetComponent<NilLink>();
            if (nil != null) nil.CommandReceived += c => { if (c.set == "pilot") Play("nil"); };   // pilot commands only
            SetupVoice(prio, nil);
        }

        void OnDestroy() => SpaagSite.NearMissed -= OnNearMiss;

        float nearMissLast = -99f;

        /// <summary>AAA round that grazed me — at most once per 0.12 s if very frequent (continuous 'crack crack' during a burst).</summary>
        void OnNearMiss(SpaagSite site, Targetable victim, Vector3 pos, float dist)
        {
            if (victim == null || victim.transform != transform || time - nearMissLast < 0.12f) return;
            nearMissLast = time;
            Play("near_miss", UnityEngine.Random.Range(0.9f, 1.15f), false);
        }

        void Update()
        {
            float dt = Time.deltaTime;
            time += dt;
            if (hull != null && hull.Hull <= 0f)
            {
                StopVoice();
                return;
            }
            UpdateMissiles(dt);
            bool aiming = EnemyAiming() && knownMissiles.Count == 0;
            bool pullUp = PullUpProvider != null && PullUpProvider();
            bool hullLow = hull != null && hull.Hull < hull.maxHull * sfxHullLowRatio;
            Loop("lock_warn", aiming, 0.9f, dt);
            Loop("pull_up", pullUp, 0.5f, dt);
            Loop("hull_low", hullLow, 1.6f, dt);
            // voice is separate from the tone category (allows a voice-only condition with tones off) — repeating warnings once at start
            if (Rising("lock_warn", aiming)) Say("lock_warn", 2, "lock_warn");
            if (Rising("pull_up", pullUp)) Say("pull_up", 1, "pull_up");
            if (Rising("hull_low", hullLow)) Say("hull_low", 3, "hull_low");
            bool ai = AiOverrideStatus.Text(ship, bridge) != "";
            if (ai && !aiOn)
            {
                Play("ai_override");
                Say("ai_override", 4, "ai_override");
            }
            aiOn = ai;
            UpdateVoice();
            UpdateContacts();
            UpdateMissileLocks();
            var cand = targeting != null ? targeting.GazeMissileCandidate() : null;
            if (cand != gazeCand && cand != null) Play("gaze_tick");
            gazeCand = cand;
        }

        // ─── Playback ───
        /// <summary>Plays once (ignored if the category is off). true if it actually played.</summary>
        public bool Play(string id, float pitch = 1f, bool logIt = true)
        {
            if (!sounds.TryGetValue(id, out var s) || !CategoryOn(s.cat)) return false;
            AudioSource p = pool[0];
            foreach (var c in pool)
                if (!c.isPlaying) { p = c; break; }
            pool.Remove(p);   // so the least recently used source comes first
            pool.Add(p);
            p.clip = s.clip;
            p.pitch = pitch;
            p.volume = Mathf.Pow(10f, (s.cat == Warning ? sfxWarningVolumeDb : sfxDetectVolumeDb) / 20f);
            p.Play();
            if (logIt) SoundPlayed?.Invoke(id, s.cat);
            return true;
        }

        bool CategoryOn(string cat) => sfxEnabled && cat switch
        {
            Warning => sfxWarningEnabled,
            Voice => sfxVoiceEnabled,
            _ => sfxDetectEnabled,
        };

        /// <summary>Repeating tone: beep every interval while active. Logs only start/end.</summary>
        void Loop(string id, bool active, float interval, float dt, float pitch = 1f)
        {
            string cat = sounds[id].cat;
            if (!active || !CategoryOn(cat))
            {
                if (loops.Remove(id)) SoundPlayed?.Invoke(id + " stop", cat);
                return;
            }
            if (!loops.ContainsKey(id))
            {
                SoundPlayed?.Invoke(id + " start", cat);
                loops[id] = 0f;
            }
            loops[id] -= dt;
            if (loops[id] > 0f) return;
            Play(id, pitch, false);
            loops[id] = interval;
        }

        readonly HashSet<string> risingOn = new HashSet<string>();

        /// <summary>true if the condition turned on this frame (independent of sound category).</summary>
        bool Rising(string key, bool on)
        {
            if (!on) { risingOn.Remove(key); return false; }
            return risingOn.Add(key);
        }

        // ─── Voice ───
        sealed class VoiceReq { public string id; public int prio; public float readyAt, expireAt, asked; }

        AudioSource voiceSrc;
        readonly List<VoiceReq> voiceQueue = new List<VoiceReq>();
        readonly Dictionary<string, AudioClip> voiceClips = new Dictionary<string, AudioClip>();
        readonly Dictionary<string, float> voiceLast = new Dictionary<string, float>();
        VoiceReq voiceNow;
        bool nilWasOnline, bciWasOnline, nilLostSaid, bciLostSaid;

        /// <summary>Cooldown before the same voice can speak again (s). 1 s if not set.</summary>
        static readonly Dictionary<string, float> VoiceCooldown = new Dictionary<string, float>
        {
            ["msl_launch"] = 2f, ["threat_sam"] = 2f, ["threat_manpads"] = 2f,
            ["threat_aaa"] = 10f, ["flare"] = 4f, ["chaff"] = 4f,
            ["link_lost"] = 5f, ["link_restored"] = 5f,
        };

        void SetupVoice(TargetPriority prio, NilLink nil)
        {
            voiceSrc = gameObject.AddComponent<AudioSource>();
            voiceSrc.playOnAwake = false;
            voiceSrc.spatialBlend = 0f;
            voiceSrc.priority = 0;   // cut last when there are many sounds

            var modes = GetComponent<FbwModeController>();
            if (modes != null)
            {
                modes.OnPanicEvasionChanged += on => { if (on) Say("evasive", 4); };
                modes.OnAssistLayerChanged += l =>
                {
                    if (!Startup) Say(l switch { AssistLayer.L3_ActiveAI => "layer3", AssistLayer.L2_Coop => "layer2", _ => "layer1" }, 6);
                };
                modes.OnFlightModeChanged += m => { if (!Startup && m == FlightMode.Barebone) Say("barebone", 6); };
            }
            var threats = GetComponent<ThreatManager>();
            if (threats != null)
                threats.ThreatAdded += t =>
                {
                    if (t.Category == ThreatCategory.AAA_Radar || t.Category == ThreatCategory.AAA_Optical) Say("threat_aaa", 5);
                };
            var disp = GetComponent<CountermeasureDispenser>();
            if (disp != null) disp.Dispensed += type => Say(type == CountermeasureType.Flare ? "flare" : "chaff", 5);
            if (prio != null) prio.PriorityReady += (r, s, src) => { if (r.Count > 0) Say("priority", 6, "priority"); };
            // link: 'lost' only if it was connected once, 'restored' only after 'lost' was spoken
            if (nil != null) nil.StatusChanged += on => LinkVoice(on, ref nilWasOnline, ref nilLostSaid);
            var bci = GetComponent<BCIStateReceiver>();
            if (bci != null) bci.LinkChanged += on => LinkVoice(on, ref bciWasOnline, ref bciLostSaid);
        }

        bool Startup => time < voiceStartupQuiet;

        void LinkVoice(bool on, ref bool wasOnline, ref bool lostSaid)
        {
            if (on)
            {
                if (lostSaid) Say("link_restored", 5);
                wasOnline = true;
                lostSaid = false;
            }
            else if (wasOnline && !Startup)
            {
                Say("link_lost", 5);
                lostSaid = true;
            }
        }

        /// <summary>
        /// Voice request. afterTone: id of the tone just played — speaks after that sound ends.
        /// Ignored if the category is off, the file is missing, or on cooldown. true if the request was accepted.
        /// </summary>
        public bool Say(string id, int priority, string afterTone = null)
        {
            if (!CategoryOn(Voice) || VoiceClip(id) == null) return false;
            float cd = VoiceCooldown.TryGetValue(id, out var c) ? c : 1f;
            if (voiceLast.TryGetValue(id, out var last) && time - last < cd) return false;
            if (voiceNow != null && voiceNow.id == id && voiceSrc.isPlaying) return false;
            foreach (var q in voiceQueue) if (q.id == id) return false;
            // wait for the tone's length only if that tone's category actually plays
            float wait = afterTone != null && sounds.TryGetValue(afterTone, out var s) && s.clip != null && CategoryOn(s.cat) ? s.clip.length + voiceGap : 0f;
            voiceQueue.Add(new VoiceReq { id = id, prio = priority, asked = time, readyAt = time + wait, expireAt = time + wait + voiceExpire });
            voiceLast[id] = time;
            return true;
        }

        AudioClip VoiceClip(string id)
        {
            if (!voiceClips.TryGetValue(id, out var clip))
                voiceClips[id] = clip = Resources.Load<AudioClip>(VoiceFolder + id);
            return clip;
        }

        void UpdateVoice()
        {
            if (voiceSrc == null) return;
            if (!CategoryOn(Voice))
            {
                StopVoice();
                return;
            }
            voiceQueue.RemoveAll(q => time > q.expireAt);
            bool busy = voiceNow != null && voiceSrc.isPlaying;
            if (!busy) voiceNow = null;

            VoiceReq next = null;
            foreach (var q in voiceQueue)
                if (time >= q.readyAt && (next == null || q.prio < next.prio || (q.prio == next.prio && q.asked < next.asked))) next = q;
            if (next == null) return;
            if (busy && !(next.prio <= 1 && next.prio < voiceNow.prio)) return;   // only urgent ones cut in

            voiceQueue.Remove(next);
            voiceNow = next;
            voiceSrc.Stop();
            voiceSrc.clip = VoiceClip(next.id);
            voiceSrc.volume = Mathf.Pow(10f, sfxVoiceVolumeDb / 20f);
            voiceSrc.Play();
            SoundPlayed?.Invoke("vo_" + next.id, Voice);
        }

        void StopVoice()
        {
            voiceQueue.Clear();
            voiceNow = null;
            if (voiceSrc != null && voiceSrc.isPlaying) voiceSrc.Stop();
        }

        /// <summary>Launch voice per incoming missile type.</summary>
        static string LaunchVoice(Targetable missile)
        {
            var cat = missile.Missile != null ? missile.Missile.Category : ThreatCategory.ARH_Missile;
            return cat switch
            {
                ThreatCategory.SAM_Heavy => "threat_sam",
                ThreatCategory.MANPADS_IR => "threat_manpads",
                _ => "msl_launch",
            };
        }

        // ─── Warnings ───
        void UpdateMissiles(float dt)
        {
            float nearest = float.PositiveInfinity;
            var alive = new HashSet<Targetable>();
            foreach (var t in Targetable.All)
            {
                if (!t.IsMissile || t.faction != Faction.Enemy || !t.IsAlive || t.Missile.target == null || t.Missile.target.transform != transform) continue;
                alive.Add(t);
                if (!knownMissiles.Contains(t))
                {
                    Play("msl_launch");
                    Say(LaunchVoice(t), 0, "msl_launch");
                }
                nearest = Mathf.Min(nearest, Vector3.Distance(transform.position, t.Position));
            }
            knownMissiles = alive;
            float k = float.IsInfinity(nearest) ? 1f : Mathf.Clamp01(nearest / sfxMissileFar);
            Loop("msl_warn", !float.IsInfinity(nearest), Mathf.Lerp(0.07f, 0.6f, k), dt, Mathf.Lerp(1.3f, 1f, k));
        }

        /// <summary>An enemy launcher in range is aiming at me.</summary>
        bool EnemyAiming()
        {
            foreach (var t in Targetable.All)
            {
                if (t.kind != ContactKind.Launcher || !t.IsAlive) continue;
                var l = t.GetComponent<EnemyLauncher>();
                if (l != null && l.Engaged && Vector3.Distance(t.Position, transform.position) <= l.launchRange) return true;
                var g = t.GetComponent<SpaagSite>();
                if (g != null && g.RadarLocking(Targetable.Of(this))) return true;   // AAA fire control radar (no warning in optical mode)
            }
            return false;
        }

        // ─── Detection ───
        void UpdateContacts()
        {
            if (targeting == null) return;
            bool newPing = false, lostPing = false;
            foreach (var t in targeting.IrstTracked)
            {
                if (!contactSeen.ContainsKey(t) || contactLost.Contains(t))
                {
                    newPing = true;
                    contactLost.Remove(t);
                }
                contactSeen[t] = time;
            }
            var drop = new List<Targetable>();
            foreach (var kv in contactSeen)
            {
                var t = kv.Key;
                if (targeting.IsIrstTracked(t)) continue;
                if (!Targetable.Valid(t)) drop.Add(t);   // destroyed · deleted: no sound
                else if (!contactLost.Contains(t) && time - kv.Value > sfxContactLostDelay)
                {
                    contactLost.Add(t);
                    lostPing = true;
                }
            }
            foreach (var t in drop)
            {
                contactSeen.Remove(t);
                contactLost.Remove(t);
            }
            if (newPing) Play("contact");      // only once if several in the same frame
            if (lostPing) Play("contact_lost");
        }

        void UpdateMissileLocks()
        {
            if (targeting == null) return;
            var ids = new List<Targetable>();
            foreach (var t in targeting.MissileLocks) if (Targetable.Valid(t)) ids.Add(t);
            bool added = false, removed = false;
            foreach (var t in ids) if (!mslLocks.Contains(t)) added = true;
            foreach (var t in mslLocks) if (!ids.Contains(t) && Targetable.Valid(t)) removed = true;   // silent when removed by a kill
            mslLocks = ids;
            if (added)
            {
                if (ids.Count >= targeting.MaxMissileLocks)
                {
                    Play("msl_full");
                    Say("msl_full", 6, "msl_full");
                }
                else Play("msl_lock", 1f + 0.12f * (ids.Count - 1));
            }
            else if (removed) Play("msl_unlock");
        }

        // ─── Waveform synthesis ───
        // segment = (start Hz, end Hz, length s, waveform, level). Hz 0 = rest.
        void BuildSounds()
        {
            var defs = new Dictionary<string, (string cat, (float f0, float f1, float len, string wave, float amp)[] segs)>
            {
                // warnings: angular (square/saw), grating sounds
                ["msl_launch"] = (Warning, new[] { (900f, 900f, .07f, "sq", .5f), (1300f, 1300f, .07f, "sq", .5f), (900f, 900f, .07f, "sq", .5f),
                                                   (1300f, 1300f, .07f, "sq", .5f), (900f, 900f, .07f, "sq", .5f), (1300f, 1300f, .09f, "sq", .5f) }),
                ["msl_warn"] = (Warning, new[] { (1250f, 1250f, .05f, "sq", .45f) }),
                ["lock_warn"] = (Warning, new[] { (620f, 620f, .16f, "saw", .4f) }),
                ["pull_up"] = (Warning, new[] { (640f, 640f, .12f, "sq", .45f), (0f, 0f, .04f, "", 0f), (460f, 460f, .14f, "sq", .45f) }),
                ["avoid"] = (Warning, new[] { (1000f, 1000f, .05f, "sq", .4f), (0f, 0f, .04f, "", 0f), (1000f, 1000f, .05f, "sq", .4f) }),
                ["hit"] = (Warning, new[] { (140f, 45f, .28f, "thud", .9f) }),
                ["near_miss"] = (Warning, new[] { (2400f, 900f, .07f, "crack", .85f) }),
                ["hull_low"] = (Warning, new[] { (330f, 330f, .3f, "tri", .5f) }),
                ["ai_override"] = (Warning, new[] { (480f, 1150f, .16f, "tri", .55f), (0f, 0f, .03f, "", 0f), (1150f, 1150f, .08f, "tri", .45f) }),
                // detection: round (sine) sounds, short and quiet
                ["contact"] = (Detect, new[] { (1750f, 1750f, .16f, "ping", .5f) }),
                ["contact_lost"] = (Detect, new[] { (720f, 720f, .2f, "ping", .45f) }),
                ["lock"] = (Detect, new[] { (1200f, 1200f, .045f, "sine", .5f), (0f, 0f, .03f, "", 0f), (1600f, 1600f, .06f, "sine", .5f) }),
                ["msl_lock"] = (Detect, new[] { (880f, 880f, .09f, "sine", .5f) }),
                ["msl_full"] = (Detect, new[] { (1320f, 1320f, .05f, "sine", .5f), (0f, 0f, .025f, "", 0f), (1320f, 1320f, .05f, "sine", .5f),
                                                (0f, 0f, .025f, "", 0f), (1760f, 1760f, .1f, "sine", .5f) }),
                ["msl_unlock"] = (Detect, new[] { (900f, 480f, .13f, "sine", .45f) }),
                ["gaze_tick"] = (Detect, new[] { (3000f, 3000f, .015f, "sine", .25f) }),
                ["nil"] = (Detect, new[] { (660f, 660f, .09f, "ping", .4f), (880f, 880f, .14f, "ping", .4f) }),
                ["priority"] = (Detect, new[] { (880f, 880f, .08f, "ping", .45f), (1100f, 1100f, .08f, "ping", .45f), (1320f, 1320f, .14f, "ping", .45f) }),
            };
            var rng = new System.Random(1);
            foreach (var kv in defs)
            {
                var clip = Render(kv.Key, kv.Value.segs, rng);   // always render → same rng order whether or not files exist
                var file = SfxBank.LoadFile(kv.Key);              // use Resources/Sfx/<id> if present
                sounds[kv.Key] = (file != null ? file : clip, kv.Value.cat);
            }
        }

        static AudioClip Render(string id, (float f0, float f1, float len, string wave, float amp)[] segs, System.Random rng)
        {
            int total = 0;
            foreach (var s in segs) total += (int)(s.len * Rate);
            var data = new float[Mathf.Max(total, 1)];
            int i = 0;
            float phase = 0f;
            foreach (var s in segs)
            {
                int n = (int)(s.len * Rate);
                for (int j = 0; j < n; j++, i++)
                {
                    float t = (float)j / n, v = 0f;
                    if (s.f0 > 0f)
                    {
                        phase = (phase + Mathf.Lerp(s.f0, s.f1, t) / Rate) % 1f;
                        float sn = Mathf.Sin(2f * Mathf.PI * phase);
                        switch (s.wave)
                        {
                            case "sq": v = Mathf.Clamp(sn * 3f, -1f, 1f) * 0.8f; break;   // soft square wave
                            case "saw": v = (phase * 2f - 1f) * 0.7f; break;
                            case "tri": v = 1f - 4f * Mathf.Abs(phase - 0.5f); break;
                            case "ping": v = (sn + 0.25f * Mathf.Sin(2f * Mathf.PI * phase * 2f)) * Mathf.Exp(-t * 4f); break;   // clear ring that fades
                            case "crack": v = (((float)rng.NextDouble() * 2f - 1f) * 0.8f + sn * 0.3f) * Mathf.Exp(-t * 14f); break;   // supersonic round shockwave
                            case "thud": v = (sn * 0.7f + ((float)rng.NextDouble() * 2f - 1f) * 0.5f * Mathf.Exp(-t * 10f)) * Mathf.Exp(-t * 5f); break;
                            default: v = sn; break;
                        }
                    }
                    // 5 ms fade in · 15 ms fade out (prevents clicks)
                    float env = Mathf.Min(Mathf.Min(j / (0.005f * Rate), 1f), Mathf.Min((n - j) / (0.015f * Rate), 1f));
                    data[i] = Mathf.Clamp(v * s.amp * env, -1f, 1f) * (32000f / 32768f);
                }
            }
            var clip = AudioClip.Create("sfx_" + id, data.Length, 1, Rate, false);
            clip.SetData(data, 0);
            return clip;
        }
    }
}
