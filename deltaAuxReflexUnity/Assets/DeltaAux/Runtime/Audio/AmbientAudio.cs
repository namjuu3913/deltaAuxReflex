using DeltaAux.Combat;
using DeltaAux.Flight;
using UnityEngine;

namespace DeltaAux.Audio
{
    /// <summary>
    /// 조종석 환경음 — 반복음 3개를 기체 상태에 맞춰 섞는다 (소리는 SfxBank, 파일 있으면 파일).
    ///   engine       추진기: 속도에 따라 높아지고, 가속(조종사 · AI 기동 모두)할수록 커짐
    ///   boost_loop   부스트 중 굉음 (+ 시작할 때 boost 한 번)
    ///   cockpit_hum  조종석 전자장비 험 (항상 작게)
    /// 선체가 0이면 모두 멈춤. CockpitAudio.sfxEnabled가 꺼지면(소리 없음 조건) 함께 꺼짐.
    /// </summary>
    public sealed class AmbientAudio : MonoBehaviour
    {
        public bool ambientEnabled = true;
        [Range(-40f, 6f)] public float engineVolumeDb = -14f;
        [Range(-40f, 6f)] public float boostVolumeDb = -10f;
        [Range(-40f, 6f)] public float humVolumeDb = -30f;
        [Tooltip("이 가속도(m/s²)에서 엔진이 가장 큼")]
        public float fullLoadAccel = 40f;
        [Tooltip("볼륨 변화 부드러움 (1/s)")]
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
            src.time = src.clip != null ? Random.Range(0f, src.clip.length * 0.9f) : 0f;   // 반복음끼리 박자가 겹치지 않게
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
