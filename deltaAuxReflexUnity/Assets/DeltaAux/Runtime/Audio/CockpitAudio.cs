using System;
using System.Collections.Generic;
using DeltaAux.AI;
using DeltaAux.Combat;
using DeltaAux.Flight;
using UnityEngine;

namespace DeltaAux.Audio
{
    /// <summary>
    /// 조종석 합성 효과음 — 경고음 · 탐지음 (Godot audio/cockpit_audio.gd 그대로. 음원 파일 없이 시작할 때 파형을 만든다).
    ///
    ///   경고 (warning)                          탐지 (detect)
    ///   msl_launch  적 미사일 새로 날아옴        contact       새 적 탐지 (IRST) / 다시 잡음
    ///   msl_warn    적 미사일 접근 (반복,        contact_lost  보이던 적을 놓침
    ///               가까울수록 빠르고 높게)      lock          총 · 소총 락온
    ///   lock_warn   적 런처 · 대공포 레이더가 나를 조준 (반복)
    ///   near_miss   대공포 탄이 곁을 스침 (충격파 '딱')
    ///   pull_up     저고도 (반복 — 지형 생기면)  msl_lock      미사일 락온 추가 (개수마다 음이 올라감)
    ///   avoid       장애물 충돌 방지 개입        msl_full      미사일 락온 가득 (6/6)
    ///   hit         피격 · 충돌 피해             msl_unlock    미사일 락온 해제 (격파로 빠진 건 소리 없음)
    ///   hull_low    선체 낮음 (반복)             gaze_tick     시선 락온 후보가 바뀜
    ///   ai_override AI가 조종에 개입 시작        nil           NIL 응답 (조종사 명령만)
    ///                                            priority      AI 우선순위 결과 도착
    /// 실험용: 실제로 난 소리는 SoundPlayed → 세션 로그 "sound". 반복음은 시작/끝만 ("msl_warn start"/"stop").
    /// 꺼진 분류의 소리는 나지도, 기록되지도 않음 (소리 없음 조건 비교용).
    ///
    /// 음성 (voice, 미리 뽑은 TTS — Resources/Voice/vo_&lt;id&gt;, edge_bridge/gen_warning_voice.py):
    ///   경고음이 먼저, 음성은 그 경고음이 끝난 뒤. 반복 경고는 시작할 때 한 번만 말함. 한 번에 한 줄,
    ///   우선순위 높은 것부터 (0이 가장 높음). 0~1순위는 말하고 있는 낮은 순위 음성을 끊고 들어감.
    ///   늦게 나오면 틀린 정보라 요청 후 voiceExpire 초가 지나면 버림. 같은 음성은 id마다 쉬는 시간이 있음.
    ///     0 msl_launch(SAM 미사일 → threat_sam, MANPADS → threat_manpads)
    ///     1 pull_up   2 lock_warn   3 hull_low   4 evasive(PANIC 회피) · ai_override
    ///     5 threat_aaa(대공포 탐지) · flare · chaff · link_lost · link_restored(NIL · BCI)
    ///     6 msl_full · priority · layer1~3 · barebone
    ///   기록: SoundPlayed("vo_&lt;id&gt;", "voice"). sfxVoiceEnabled를 끄면 삑만 나는 조건.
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
        [Tooltip("이 거리(m)에서 미사일 경보가 가장 느리게 울림")]
        public float sfxMissileFar = 1500f;
        [Tooltip("선체가 이 비율 아래면 hull_low 반복")]
        public float sfxHullLowRatio = 0.3f;
        [Tooltip("보이던 적이 이 시간(s) 이상 안 보이면 contact_lost")]
        public float sfxContactLostDelay = 1.5f;
        [Tooltip("무기 · 피격 · 폭발음(CombatAudio)과 환경음(AmbientAudio)이 없으면 같이 붙임")]
        public bool addCombatAndAmbient = true;

        [Header("Voice")]
        public bool sfxVoiceEnabled = true;
        [Range(-40f, 6f)] public float sfxVoiceVolumeDb = -2f;
        [Tooltip("경고음이 끝나고 음성이 나오기까지 (s)")]
        public float voiceGap = 0.05f;
        [Tooltip("요청 후 이 시간(s) 안에 못 나온 음성은 버림 (늦은 경고는 틀린 정보)")]
        public float voiceExpire = 2.5f;
        [Tooltip("게임 시작 후 이 시간(s) 동안은 모드 · 레이어 · 링크 음성 안 함 (초기 설정값 알림 방지)")]
        public float voiceStartupQuiet = 2f;

        /// <summary>(소리 id, 분류)</summary>
        public event Action<string, string> SoundPlayed;

        /// <summary>지면 위 고도 경고 (지형이 생기면 맵 쪽이 채움).</summary>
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
            if (hull != null) hull.Damaged += (_, __) => Play("hit");   // 미사일 피격 · 충돌 피해 모두
            if (targeting != null) targeting.TargetLocked += _ => Play("lock");
            if (targeting != null) targeting.MissileLockAdded += _ => Play("lock");   // 시선 + 락온 버튼으로 미사일 락온 추가
            if (bridge != null) bridge.AvoidStarted += _ => Play("avoid");
            var prio = GetComponent<TargetPriority>();
            if (prio != null) prio.PriorityReady += (r, s, src) => { if (r.Count > 0) Play("priority"); };
            SpaagSite.NearMissed += OnNearMiss;
            var nil = GetComponent<NilLink>();
            if (nil != null) nil.CommandReceived += c => { if (c.set == "pilot") Play("nil"); };   // 조종사 명령만
            SetupVoice(prio, nil);
        }

        void OnDestroy() => SpaagSite.NearMissed -= OnNearMiss;

        float nearMissLast = -99f;

        /// <summary>나를 스친 대공포 탄 — 너무 잦으면 0.12 s에 한 번 (점사 중 연속 '딱딱').</summary>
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
            // 음성은 경고음 분류와 따로 (경고음을 꺼도 음성만 나는 조건 가능) — 반복 경고는 시작할 때 한 번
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

        // ─── 재생 ───
        /// <summary>한 번 재생 (분류가 꺼져 있으면 무시). 실제로 재생했으면 true.</summary>
        public bool Play(string id, float pitch = 1f, bool logIt = true)
        {
            if (!sounds.TryGetValue(id, out var s) || !CategoryOn(s.cat)) return false;
            AudioSource p = pool[0];
            foreach (var c in pool)
                if (!c.isPlaying) { p = c; break; }
            pool.Remove(p);   // 가장 오래 전에 쓴 소스가 앞으로 오게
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

        /// <summary>반복음: active인 동안 interval마다 삑. 기록은 시작/끝만.</summary>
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

        /// <summary>조건이 이번 프레임에 켜졌으면 true (소리 분류와 무관).</summary>
        bool Rising(string key, bool on)
        {
            if (!on) { risingOn.Remove(key); return false; }
            return risingOn.Add(key);
        }

        // ─── 음성 ───
        sealed class VoiceReq { public string id; public int prio; public float readyAt, expireAt, asked; }

        AudioSource voiceSrc;
        readonly List<VoiceReq> voiceQueue = new List<VoiceReq>();
        readonly Dictionary<string, AudioClip> voiceClips = new Dictionary<string, AudioClip>();
        readonly Dictionary<string, float> voiceLast = new Dictionary<string, float>();
        VoiceReq voiceNow;
        bool nilWasOnline, bciWasOnline, nilLostSaid, bciLostSaid;

        /// <summary>같은 음성을 다시 말하기까지 쉬는 시간 (s). 없으면 1 s.</summary>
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
            voiceSrc.priority = 0;   // 소리가 많을 때 가장 늦게 잘림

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
            // 링크: 한 번 연결된 적이 있어야 '끊김', 끊김을 말한 뒤에만 '복구'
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
        /// 음성 요청. afterTone: 방금 울린 경고음 id — 그 소리가 끝난 뒤에 말함.
        /// 분류가 꺼졌거나 파일이 없거나 쉬는 시간이면 무시. 요청을 받았으면 true.
        /// </summary>
        public bool Say(string id, int priority, string afterTone = null)
        {
            if (!CategoryOn(Voice) || VoiceClip(id) == null) return false;
            float cd = VoiceCooldown.TryGetValue(id, out var c) ? c : 1f;
            if (voiceLast.TryGetValue(id, out var last) && time - last < cd) return false;
            if (voiceNow != null && voiceNow.id == id && voiceSrc.isPlaying) return false;
            foreach (var q in voiceQueue) if (q.id == id) return false;
            // 경고음이 실제로 울리는 분류일 때만 그 길이만큼 기다림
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
            if (busy && !(next.prio <= 1 && next.prio < voiceNow.prio)) return;   // 급한 것만 끊고 들어감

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

        /// <summary>날아오는 미사일 종류별 발사 음성.</summary>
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

        // ─── 경고 ───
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

        /// <summary>적 런처가 사정거리 안에서 나를 노리는 중.</summary>
        bool EnemyAiming()
        {
            foreach (var t in Targetable.All)
            {
                if (t.kind != ContactKind.Launcher || !t.IsAlive) continue;
                var l = t.GetComponent<EnemyLauncher>();
                if (l != null && l.Engaged && Vector3.Distance(t.Position, transform.position) <= l.launchRange) return true;
                var g = t.GetComponent<SpaagSite>();
                if (g != null && g.RadarLocking(Targetable.Of(this))) return true;   // 대공포 사격 통제 레이더 (광학 모드는 무경보)
            }
            return false;
        }

        // ─── 탐지 ───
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
                if (!Targetable.Valid(t)) drop.Add(t);   // 격파 · 삭제: 소리 없음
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
            if (newPing) Play("contact");      // 같은 프레임에 여럿이면 한 번만
            if (lostPing) Play("contact_lost");
        }

        void UpdateMissileLocks()
        {
            if (targeting == null) return;
            var ids = new List<Targetable>();
            foreach (var t in targeting.MissileLocks) if (Targetable.Valid(t)) ids.Add(t);
            bool added = false, removed = false;
            foreach (var t in ids) if (!mslLocks.Contains(t)) added = true;
            foreach (var t in mslLocks) if (!ids.Contains(t) && Targetable.Valid(t)) removed = true;   // 격파로 빠진 건 소리 없음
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

        // ─── 파형 합성 ───
        // 구간 = (시작 Hz, 끝 Hz, 길이 s, 파형, 세기). Hz 0 = 쉼.
        void BuildSounds()
        {
            var defs = new Dictionary<string, (string cat, (float f0, float f1, float len, string wave, float amp)[] segs)>
            {
                // 경고: 각지고(사각파/톱니) 거슬리는 소리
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
                // 탐지: 둥근(사인) 소리, 짧고 작게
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
                var clip = Render(kv.Key, kv.Value.segs, rng);   // 항상 렌더 → 파일 유무와 상관없이 rng 순서 같음
                var file = SfxBank.LoadFile(kv.Key);              // Resources/Sfx/<id> 가 있으면 그 파일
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
                            case "sq": v = Mathf.Clamp(sn * 3f, -1f, 1f) * 0.8f; break;   // 부드러운 사각파
                            case "saw": v = (phase * 2f - 1f) * 0.7f; break;
                            case "tri": v = 1f - 4f * Mathf.Abs(phase - 0.5f); break;
                            case "ping": v = (sn + 0.25f * Mathf.Sin(2f * Mathf.PI * phase * 2f)) * Mathf.Exp(-t * 4f); break;   // 맑게 울리고 사라짐
                            case "crack": v = (((float)rng.NextDouble() * 2f - 1f) * 0.8f + sn * 0.3f) * Mathf.Exp(-t * 14f); break;   // 초음속 탄 충격파
                            case "thud": v = (sn * 0.7f + ((float)rng.NextDouble() * 2f - 1f) * 0.5f * Mathf.Exp(-t * 10f)) * Mathf.Exp(-t * 5f); break;
                            default: v = sn; break;
                        }
                    }
                    // 시작 5 ms · 끝 15 ms 페이드 (딸깍 소리 방지)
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
