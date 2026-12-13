using System.Collections.Generic;
using DeltaAux.Combat;
using DeltaAux.Flight;
using UnityEngine;

namespace DeltaAux.Audio
{
    /// <summary>
    /// 무기 · 피격 · 외부 전투음 (소리는 SfxBank — Resources/Sfx/&lt;id&gt; 파일이 있으면 파일, 없으면 합성).
    ///
    ///   내 무기 (2D, 머리 고정)   발칸 연사 루프 + 총열 회전음 · 과열 / 레일건 발사 · 재장전 · 장전 완료 /
    ///                            120 mm 포성 · 장전 완료 / 미사일 발사 / 에너지 검 휘두름 · 돌진 · 타격 /
    ///                            플레어 · 채프 / 무기 전환
    ///   피격                      내 탄이 적에게 명중(틱) / 선체에 탄 · 미사일 · 충돌
    ///   외부 (3D, 위치 있음)      모든 폭발(크기별 3단) · 적 미사일 발사 · 날아가는 미사일 로켓음(도플러) · 대공포 · CIWS 연사
    ///
    /// 외부 소리는 조종석 너머로 듣는 소리: 저역 통과(insulationCutoff) + 거리가 멀수록 더 먹먹하게,
    /// 소리 속도(343 m/s)만큼 늦게 도착 (먼 폭발은 섬광 뒤에 '쿵').
    /// CockpitAudio.sfxEnabled가 꺼져 있으면(소리 없음 실험 조건) 함께 꺼진다.
    /// </summary>
    public sealed class CombatAudio : MonoBehaviour
    {
        [Header("Volume (dB)")]
        public bool combatEnabled = true;
        [Range(-40f, 6f)] public float weaponVolumeDb = -8f;
        [Range(-40f, 6f)] public float impactVolumeDb = -4f;
        [Range(-40f, 6f)] public float worldVolumeDb = -2f;

        [Header("External sound")]
        [Tooltip("조종석 차음: 외부 소리 저역 통과 (Hz, 가까울 때)")]
        public float insulationCutoff = 3500f;
        [Tooltip("멀리서 들리는 소리의 저역 통과 (Hz, maxDistance에서)")]
        public float distantCutoff = 500f;
        [Tooltip("소리 속도만큼 늦게 들림")]
        public bool speedOfSoundDelay = true;
        public float speedOfSound = 343f;
        [Tooltip("날아가는 미사일 로켓음의 도플러 (0 = 끔)")]
        [Range(0f, 1f)] public float missileDoppler = 0.5f;

        ShipFlight ship;
        ShipWeapons weapons;
        PlayerHull hull;
        CountermeasureDispenser dispenser;
        CockpitAudio cockpit;
        Targetable self;

        // 2D
        readonly List<AudioSource> pool2D = new List<AudioSource>();
        AudioSource gunLoop, gunSpin;
        float gunLastFire = -99f, hitConfirmLast = -99f, hullBulletLast = -99f;
        bool overheated, rifleReloading, cannonLoading;

        // 3D
        sealed class Voice3D { public AudioSource src; public AudioLowPassFilter lp; public float busyUntil; }
        readonly List<Voice3D> pool3D = new List<Voice3D>();
        readonly Dictionary<Targetable, AudioSource> knownMissiles = new Dictionary<Targetable, AudioSource>();
        readonly Dictionary<BallisticWeapon, (AudioSource src, float last)> guns = new Dictionary<BallisticWeapon, (AudioSource, float)>();
        float smallBoomLast = -99f;
        float time;

        bool On => combatEnabled && (cockpit == null || cockpit.sfxEnabled);
        static float Db(float db) => Mathf.Pow(10f, db / 20f);

        void Awake()
        {
            ship = GetComponent<ShipFlight>();
            weapons = GetComponent<ShipWeapons>();
            hull = GetComponent<PlayerHull>();
            dispenser = GetComponentInChildren<CountermeasureDispenser>();
            cockpit = GetComponent<CockpitAudio>();
            self = GetComponent<Targetable>();

            var root2D = new GameObject("CombatAudio 2D").transform;
            root2D.SetParent(transform, false);
            for (int i = 0; i < 8; i++) pool2D.Add(Make2D(root2D, false));
            gunLoop = Make2D(root2D, true);
            gunSpin = Make2D(root2D, true);
            gunLoop.clip = SfxBank.Get("gun_fire");
            gunSpin.clip = SfxBank.Get("gun_spin");

            for (int i = 0; i < 16; i++)
            {
                var go = new GameObject("CombatAudio 3D");   // 월드에 둠 (기체를 따라가지 않음)
                var v = new Voice3D { src = go.AddComponent<AudioSource>(), lp = go.AddComponent<AudioLowPassFilter>() };
                Setup3D(v.src, false);
                pool3D.Add(v);
            }
        }

        void OnEnable()
        {
            if (weapons != null)
            {
                weapons.RoundsFired += OnRoundsFired;
                weapons.MissileFired += OnMissileFired;
                weapons.MeleeSwung += OnMeleeSwung;
                weapons.MeleeHit += OnMeleeHit;
                weapons.WeaponChanged += OnWeaponChanged;
            }
            if (hull != null)
            {
                hull.Damaged += OnDamaged;
                hull.Impacted += OnImpacted;
            }
            if (dispenser != null) dispenser.Dispensed += OnDispensed;
            BulletSystem.Instance.Hit += OnBulletHit;
            CombatFx.Exploded += OnExploded;
            BallisticWeapon.AnyFired += OnGunFired;
            FloatingOrigin.Shifted += OnOriginShift;
        }

        void OnDisable()
        {
            if (weapons != null)
            {
                weapons.RoundsFired -= OnRoundsFired;
                weapons.MissileFired -= OnMissileFired;
                weapons.MeleeSwung -= OnMeleeSwung;
                weapons.MeleeHit -= OnMeleeHit;
                weapons.WeaponChanged -= OnWeaponChanged;
            }
            if (hull != null)
            {
                hull.Damaged -= OnDamaged;
                hull.Impacted -= OnImpacted;
            }
            if (dispenser != null) dispenser.Dispensed -= OnDispensed;
            var bs = FindFirstObjectByType<BulletSystem>();   // 종료 중에 Instance가 새로 만들지 않게
            if (bs != null) bs.Hit -= OnBulletHit;
            CombatFx.Exploded -= OnExploded;
            BallisticWeapon.AnyFired -= OnGunFired;
            FloatingOrigin.Shifted -= OnOriginShift;
        }

        void OnDestroy()
        {
            foreach (var v in pool3D) if (v.src != null) Destroy(v.src.gameObject);
        }

        // ─────────────────────────── 매 프레임 ───────────────────────────

        void Update()
        {
            time += Time.deltaTime;
            bool alive = hull == null || hull.Hull > 0f;
            UpdateGun(alive);
            UpdateWeaponStates(alive);
            UpdateMissiles();
            UpdateGuns();
        }

        void UpdateGun(bool alive)
        {
            bool firing = On && alive && time - gunLastFire < 0.07f;
            SetLoop(gunLoop, firing, Db(weaponVolumeDb), 1f);
            float spin = weapons != null && alive && On ? weapons.GunSpin : 0f;
            SetLoop(gunSpin, spin > 0.02f, Db(weaponVolumeDb - 10f) * spin, 0.6f + 0.6f * spin);
        }

        void UpdateWeaponStates(bool alive)
        {
            if (weapons == null) return;
            bool oh = weapons.GunOverheatLeft > 0f;
            if (oh && !overheated && alive) Play2D("gun_overheat", weaponVolumeDb);
            overheated = oh;

            bool rl = weapons.RifleReloadLeft > 0f;
            if (rl && !rifleReloading && alive) Play2D("rail_reload", weaponVolumeDb - 4f);
            if (!rl && rifleReloading && alive) Play2D("rail_ready", weaponVolumeDb - 4f);
            rifleReloading = rl;

            bool cl = weapons.CannonReloadLeft > 0f;
            if (!cl && cannonLoading && alive) Play2D("cannon_ready", weaponVolumeDb - 2f);
            cannonLoading = cl;
        }

        /// <summary>새로 나타난 미사일: 적 미사일이면 발사음(3D), 모든 미사일에 로켓음 루프를 붙임.</summary>
        void UpdateMissiles()
        {
            foreach (var t in Targetable.All)
            {
                if (!t.IsMissile || !t.IsAlive || knownMissiles.ContainsKey(t)) continue;
                if (t.faction != Faction.Player) Play3D("ext_msl_launch", t.Position, worldVolumeDb, 1f, 40f, 6000f);
                knownMissiles[t] = AttachMotor(t);
            }
            List<Targetable> gone = null;
            foreach (var kv in knownMissiles)
            {
                var src = kv.Value;
                if (kv.Key == null || !kv.Key.IsAlive)
                {
                    if (src != null) src.Stop();   // 기폭 · 격추 → 로켓음 끝 (오브젝트는 곧 사라짐)
                    (gone ??= new List<Targetable>()).Add(kv.Key);
                }
                else if (src != null) src.volume = On ? Db(worldVolumeDb - 4f) : 0f;
            }
            if (gone != null) foreach (var t in gone) knownMissiles.Remove(t);
        }

        AudioSource AttachMotor(Targetable t)
        {
            var src = t.gameObject.AddComponent<AudioSource>();   // 미사일과 함께 사라짐
            Setup3D(src, true);
            src.clip = SfxBank.Get("msl_motor");
            src.minDistance = 15f;
            src.maxDistance = 2500f;
            src.dopplerLevel = missileDoppler;
            src.volume = On ? Db(worldVolumeDb - 4f) : 0f;
            src.pitch = Random.Range(0.92f, 1.08f);
            var lp = t.gameObject.AddComponent<AudioLowPassFilter>();
            lp.cutoffFrequency = insulationCutoff;
            src.Play();
            return src;
        }

        void UpdateGuns()
        {
            List<BallisticWeapon> drop = null;
            foreach (var kv in guns)
            {
                var (src, last) = kv.Value;
                if (kv.Key == null || src == null) { (drop ??= new List<BallisticWeapon>()).Add(kv.Key); continue; }
                SetLoop(src, On && time - last < 0.08f, Db(worldVolumeDb - 2f), src.pitch);
            }
            if (drop != null) foreach (var g in drop) guns.Remove(g);
        }

        // ─────────────────────────── 이벤트 ───────────────────────────

        void OnRoundsFired(Weapon w, int n)
        {
            switch (w)
            {
                case Weapon.Gun: gunLastFire = time; break;
                case Weapon.Rifle: Play2D("rail_fire", weaponVolumeDb, Random.Range(0.97f, 1.03f)); break;
                case Weapon.Cannon: Play2D("cannon_fire", weaponVolumeDb + 2f); break;
            }
        }

        void OnMissileFired(HomingMissile m) => Play2D("msl_fire", weaponVolumeDb, Random.Range(0.95f, 1.05f));
        void OnMeleeSwung(bool lunge) => Play2D(lunge ? "sword_lunge" : "sword_swing", weaponVolumeDb, Random.Range(0.95f, 1.08f));
        void OnMeleeHit(Targetable t) => Play2D("sword_hit", impactVolumeDb);
        void OnWeaponChanged(Weapon w) => Play2D("weapon_switch", weaponVolumeDb - 6f);
        void OnDispensed(CountermeasureType type) => Play2D(type == CountermeasureType.Flare ? "flare" : "chaff", weaponVolumeDb - 3f, Random.Range(0.94f, 1.06f));

        /// <summary>내 탄이 적에게 명중 — 발칸은 초당 수십 발이라 0.07 s에 한 번.</summary>
        void OnBulletHit(IDamageable d, string source)
        {
            if (d == null || d.Faction == Faction.Player || time - hitConfirmLast < 0.07f) return;
            hitConfirmLast = time;
            Play2D("hit_confirm", weaponVolumeDb - 4f, source == "bullet" ? Random.Range(0.95f, 1.1f) : 0.8f);
        }

        void OnDamaged(float amount, string source)
        {
            switch (source)
            {
                case "missile": Play2D("hull_blast", impactVolumeDb + 2f); break;
                case "impact": break;   // OnImpacted가 처리
                default:
                    if (time - hullBulletLast < 0.06f) return;
                    hullBulletLast = time;
                    Play2D("hull_bullet", impactVolumeDb, Random.Range(0.9f, 1.12f));
                    break;
            }
        }

        void OnImpacted(float dv, bool damaging)
        {
            if (dv < 2f) return;   // 살짝 스침은 무시
            Play2D(damaging ? "impact_heavy" : "impact_light", impactVolumeDb + (damaging ? 2f : Mathf.Lerp(-12f, -2f, dv / 10f)));
        }

        /// <summary>폭발: 크기(endScale)로 3단 — 공중 폭발탄 불꽃(작음)은 초당 12회까지.</summary>
        void OnExploded(Vector3 pos, float scale)
        {
            string id;
            float minD, maxD, vol = worldVolumeDb;
            if (scale >= 9f) { id = "explosion_large"; minD = 60f; maxD = 9000f; }
            else if (scale >= 3.5f) { id = "explosion"; minD = 35f; maxD = 6000f; }
            else
            {
                if (time - smallBoomLast < 0.08f) return;
                smallBoomLast = time;
                id = "explosion_small"; minD = 12f; maxD = 2500f; vol -= 4f;
            }
            Play3D(id, pos, vol, Random.Range(0.9f, 1.1f), minD, maxD);
        }

        /// <summary>대공포 · CIWS 기관포: 총구에 반복음을 붙여 쏘는 동안 울림.</summary>
        void OnGunFired(BallisticWeapon w, int n)
        {
            if (guns.TryGetValue(w, out var g) && g.src != null)
            {
                guns[w] = (g.src, time);
                return;
            }
            var go = new GameObject("GunAudio");
            go.transform.SetParent(w.Muzzle, false);
            var src = go.AddComponent<AudioSource>();
            Setup3D(src, true);
            src.clip = SfxBank.Get("aaa_fire");
            src.minDistance = 25f;
            src.maxDistance = 4000f;
            src.pitch = w.roundsPerMinute > 0f ? Mathf.Clamp(w.roundsPerMinute / 2400f, 0.7f, 1.6f) : 1f;   // 빨리 쏘는 총은 높게
            go.AddComponent<AudioLowPassFilter>().cutoffFrequency = insulationCutoff;
            guns[w] = (src, time);
        }

        void OnOriginShift(Vector3 delta)
        {
            foreach (var v in pool3D) if (v.src != null) v.src.transform.position += delta;   // 지연 재생 중인 폭발음 위치 유지
        }

        // ─────────────────────────── 재생 ───────────────────────────

        AudioSource Make2D(Transform parent, bool loop)
        {
            var src = parent.gameObject.AddComponent<AudioSource>();
            src.playOnAwake = false;
            src.loop = loop;
            src.spatialBlend = 0f;
            return src;
        }

        static void Setup3D(AudioSource src, bool loop)
        {
            src.playOnAwake = false;
            src.loop = loop;
            src.spatialBlend = 1f;
            src.rolloffMode = AudioRolloffMode.Logarithmic;
            src.dopplerLevel = 0f;   // 플로팅 원점 이동 때 튀지 않게 (미사일 로켓음만 따로 켬)
            src.spread = 30f;
        }

        void SetLoop(AudioSource src, bool on, float volume, float pitch)
        {
            if (on)
            {
                src.volume = volume;
                src.pitch = pitch;
                if (!src.isPlaying) src.Play();
            }
            else if (src.isPlaying) src.Stop();
        }

        public bool Play2D(string id, float db, float pitch = 1f)
        {
            if (!On) return false;
            var clip = SfxBank.Get(id);
            if (clip == null) return false;
            AudioSource p = pool2D[0];
            foreach (var c in pool2D)
                if (!c.isPlaying) { p = c; break; }
            pool2D.Remove(p);
            pool2D.Add(p);
            p.clip = clip;
            p.pitch = pitch;
            p.volume = Db(db);
            p.Play();
            return true;
        }

        /// <summary>월드 위치에서 한 번 (거리 감쇠 · 먹먹해짐 · 소리 속도 지연).</summary>
        public bool Play3D(string id, Vector3 pos, float db, float pitch, float minDistance, float maxDistance)
        {
            if (!On) return false;
            var clip = SfxBank.Get(id);
            if (clip == null) return false;
            var listener = ListenerPosition();
            float dist = Vector3.Distance(listener, pos);
            if (dist > maxDistance) return false;
            Voice3D v = null;
            foreach (var c in pool3D)
                if (time >= c.busyUntil) { v = c; break; }
            if (v == null)
            {
                v = pool3D[0];   // 다 쓰는 중이면 가장 오래된 것
                foreach (var c in pool3D) if (c.busyUntil < v.busyUntil) v = c;
            }
            float delay = speedOfSoundDelay ? dist / Mathf.Max(speedOfSound, 1f) : 0f;
            v.src.transform.position = pos;
            v.src.clip = clip;
            v.src.pitch = pitch;
            v.src.volume = Db(db);
            v.src.minDistance = minDistance;
            v.src.maxDistance = maxDistance;
            float k = Mathf.Clamp01(Mathf.Log(Mathf.Max(dist, minDistance) / minDistance) / Mathf.Log(maxDistance / minDistance));
            v.lp.cutoffFrequency = Mathf.Lerp(insulationCutoff, distantCutoff, k);
            v.src.Stop();
            if (delay > 0.01f) v.src.PlayDelayed(delay);
            else v.src.Play();
            v.busyUntil = time + delay + clip.length / Mathf.Max(pitch, 0.1f);
            return true;
        }

        Vector3 ListenerPosition()
        {
            var l = FindListener();
            return l != null ? l.transform.position : transform.position;
        }

        AudioListener listener;
        AudioListener FindListener()
        {
            if (listener == null || !listener.isActiveAndEnabled) listener = FindFirstObjectByType<AudioListener>();
            return listener;
        }
    }
}
