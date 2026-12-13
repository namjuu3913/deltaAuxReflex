using System.Collections.Generic;
using DeltaAux.Combat;
using DeltaAux.Flight;
using UnityEngine;

namespace DeltaAux.Audio
{
    /// <summary>
    /// Weapon · hit · external combat sounds (from SfxBank — Resources/Sfx/&lt;id&gt; files if present, otherwise synthesized).
    ///
    ///   my weapons (2D, head-fixed)  Vulcan fire loop + barrel spin · overheat / railgun fire · reload · ready /
    ///                            120 mm cannon report · ready / missile launch / energy sword swing · charge · strike /
    ///                            flares · chaff / weapon switch
    ///   hits                      my round hits an enemy (tick) / rounds · missiles · collisions on the hull
    ///   external (3D, positional) all explosions (3 sizes) · enemy missile launch · in-flight missile rocket sound (Doppler) · AA guns · CIWS fire
    ///
    /// External sounds are heard through the cockpit: low-pass (insulationCutoff) + more muffled with distance,
    /// and arrive delayed by the speed of sound (343 m/s) (a distant explosion 'booms' after the flash).
    /// Turned off together when CockpitAudio.sfxEnabled is off (no-sound experiment condition).
    /// </summary>
    public sealed class CombatAudio : MonoBehaviour
    {
        [Header("Volume (dB)")]
        public bool combatEnabled = true;
        [Range(-40f, 6f)] public float weaponVolumeDb = -8f;
        [Range(-40f, 6f)] public float impactVolumeDb = -4f;
        [Range(-40f, 6f)] public float worldVolumeDb = -2f;

        [Header("External sound")]
        [Tooltip("Cockpit insulation: low-pass on external sounds (Hz, when close)")]
        public float insulationCutoff = 3500f;
        [Tooltip("Low-pass for distant sounds (Hz, at maxDistance)")]
        public float distantCutoff = 500f;
        [Tooltip("Heard delayed by the speed of sound")]
        public bool speedOfSoundDelay = true;
        public float speedOfSound = 343f;
        [Tooltip("Doppler on in-flight missile rocket sounds (0 = off)")]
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
                var go = new GameObject("CombatAudio 3D");   // placed in the world (does not follow the ship)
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
            var bs = FindFirstObjectByType<BulletSystem>();   // so Instance does not create a new one during shutdown
            if (bs != null) bs.Hit -= OnBulletHit;
            CombatFx.Exploded -= OnExploded;
            BallisticWeapon.AnyFired -= OnGunFired;
            FloatingOrigin.Shifted -= OnOriginShift;
        }

        void OnDestroy()
        {
            foreach (var v in pool3D) if (v.src != null) Destroy(v.src.gameObject);
        }

        // ─────────────────────────── Every frame ───────────────────────────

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

        /// <summary>Newly appeared missile: launch sound (3D) if it is an enemy missile; attaches a rocket loop to every missile.</summary>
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
                    if (src != null) src.Stop();   // detonated · shot down → rocket sound ends (object disappears soon)
                    (gone ??= new List<Targetable>()).Add(kv.Key);
                }
                else if (src != null) src.volume = On ? Db(worldVolumeDb - 4f) : 0f;
            }
            if (gone != null) foreach (var t in gone) knownMissiles.Remove(t);
        }

        AudioSource AttachMotor(Targetable t)
        {
            var src = t.gameObject.AddComponent<AudioSource>();   // disappears with the missile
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

        // ─────────────────────────── Events ───────────────────────────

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

        /// <summary>My round hits an enemy — the Vulcan fires dozens per second, so once per 0.07 s.</summary>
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
                case "impact": break;   // handled by OnImpacted
                default:
                    if (time - hullBulletLast < 0.06f) return;
                    hullBulletLast = time;
                    Play2D("hull_bullet", impactVolumeDb, Random.Range(0.9f, 1.12f));
                    break;
            }
        }

        void OnImpacted(float dv, bool damaging)
        {
            if (dv < 2f) return;   // ignore light grazes
            Play2D(damaging ? "impact_heavy" : "impact_light", impactVolumeDb + (damaging ? 2f : Mathf.Lerp(-12f, -2f, dv / 10f)));
        }

        /// <summary>Explosions: 3 tiers by size (endScale) — airburst round sparks (small) capped at 12 per second.</summary>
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

        /// <summary>AA guns · CIWS cannons: attach a loop at the muzzle that plays while firing.</summary>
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
            src.pitch = w.roundsPerMinute > 0f ? Mathf.Clamp(w.roundsPerMinute / 2400f, 0.7f, 1.6f) : 1f;   // faster-firing guns sound higher
            go.AddComponent<AudioLowPassFilter>().cutoffFrequency = insulationCutoff;
            guns[w] = (src, time);
        }

        void OnOriginShift(Vector3 delta)
        {
            foreach (var v in pool3D) if (v.src != null) v.src.transform.position += delta;   // keep positions of delayed explosion sounds
        }

        // ─────────────────────────── Playback ───────────────────────────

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
            src.dopplerLevel = 0f;   // no jumps on floating origin shifts (only missile rocket sounds enable it separately)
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

        /// <summary>Once at a world position (distance attenuation · muffling · speed-of-sound delay).</summary>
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
                v = pool3D[0];   // if all are in use, the oldest one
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
