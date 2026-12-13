using DeltaAux.Combat;
using DeltaAux.Flight;
using UnityEngine;

namespace DeltaAux.Audio
{
    /// <summary>
    /// Cockpit ambience — mixes 3 loops according to ship state (sounds from SfxBank, or files if present).
    ///   engine       thrusters: pitch rises with speed, louder with acceleration (pilot · AI maneuvers alike)
    ///   boost_loop   roar while boosting (+ a single boost sound at start)
    ///   cockpit_hum  cockpit electronics hum (always quiet)
    /// All stop when the hull is at 0. Turned off together when CockpitAudio.sfxEnabled is off (no-sound condition).
    /// </summary>
    public sealed class AmbientAudio : MonoBehaviour
    {
        public bool ambientEnabled = true;
        [Range(-40f, 6f)] public float engineVolumeDb = -14f;
        [Range(-40f, 6f)] public float boostVolumeDb = -10f;
        [Range(-40f, 6f)] public float humVolumeDb = -30f;
        [Tooltip("Engine is loudest at this acceleration (m/s²)")]
        public float fullLoadAccel = 40f;
        [Tooltip("Volume smoothing (1/s)")]
        public float smoothing = 6f;

        ShipFlight ship;
        PlayerHull hull;
        CockpitAudio cockpit;
        AudioSource engine, boost, hum, oneShot;
        Vector3 lastVel;
        bool haveVel;
        float load, boostLevel;

        bool On => ambientEnabled && (cockpit == null || cockpit.sfxEnabled);
        static float Db(float db) => Mathf.Pow(10f, db / 20f);

        void Awake()
        {
            ship = GetComponent<ShipFlight>();
            hull = GetComponent<PlayerHull>();
            cockpit = GetComponent<CockpitAudio>();
            var root = new GameObject("AmbientAudio").transform;
            root.SetParent(transform, false);
            engine = MakeLoop(root, "engine");
            boost = MakeLoop(root, "boost_loop");
            hum = MakeLoop(root, "cockpit_hum");
            oneShot = root.gameObject.AddComponent<AudioSource>();
            oneShot.playOnAwake = false;
            oneShot.spatialBlend = 0f;
        }

        void OnEnable()
        {
            if (ship != null) ship.BoostStarted += OnBoost;
        }

        void OnDisable()
        {
            if (ship != null) ship.BoostStarted -= OnBoost;
        }

        void OnBoost(Vector3 dir)
        {
            if (!On || Dead) return;
            var clip = SfxBank.Get("boost");
            if (clip != null) oneShot.PlayOneShot(clip, Db(boostVolumeDb));
        }

        bool Dead => hull != null && hull.Hull <= 0f;

        AudioSource MakeLoop(Transform root, string id)
        {
            var src = root.gameObject.AddComponent<AudioSource>();
            src.playOnAwake = false;
            src.loop = true;
            src.spatialBlend = 0f;
            src.clip = SfxBank.Get(id);
            src.volume = 0f;
            src.time = src.clip != null ? Random.Range(0f, src.clip.length * 0.9f) : 0f;   // so the loops do not line up rhythmically
            return src;
        }

        void Update()
        {
            float dt = Time.deltaTime;
            bool on = On && !Dead && ship != null && ship.Body != null;
            float speed = 0f;
            if (on)
            {
                var v = ship.Body.linearVelocity;
                float accel = haveVel && dt > 0f ? (v - lastVel).magnitude / dt : 0f;
                lastVel = v;
                haveVel = true;
                speed = v.magnitude;
                load = Mathf.Lerp(load, Mathf.Clamp01(accel / Mathf.Max(fullLoadAccel, 1f)), 1f - Mathf.Exp(-4f * dt));
                boostLevel = Mathf.MoveTowards(boostLevel, ship.IsBoosting || ship.IsAiBoosting ? 1f : 0f, dt * 5f);
            }
            else
            {
                haveVel = false;
                load = boostLevel = 0f;
            }

            float top = ship != null ? Mathf.Max(ship.TopSpeed, 1f) : 300f;
            float s = Mathf.Clamp01(speed / top);
            Mix(engine, on, Db(engineVolumeDb) * (0.45f + 0.55f * load), 0.8f + 0.45f * s + 0.15f * load, dt);
            Mix(boost, on && boostLevel > 0.01f, Db(boostVolumeDb) * boostLevel, 0.9f + 0.2f * s, dt);
            Mix(hum, on, Db(humVolumeDb), 1f, dt);
        }

        void Mix(AudioSource src, bool active, float volume, float pitch, float dt)
        {
            if (src.clip == null) return;
            float target = active ? volume : 0f;
            src.volume = Mathf.Lerp(src.volume, target, 1f - Mathf.Exp(-smoothing * dt));
            src.pitch = pitch;
            if (src.volume > 0.0005f) { if (!src.isPlaying) src.Play(); }
            else if (!active && src.isPlaying) src.Stop();
        }
    }
}
