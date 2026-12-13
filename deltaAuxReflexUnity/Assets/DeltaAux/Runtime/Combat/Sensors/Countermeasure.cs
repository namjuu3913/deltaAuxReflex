using System;
using System.Collections.Generic;
using UnityEngine;

namespace DeltaAux.Combat
{
    public enum CountermeasureType { Chaff, Flare }

    /// <summary>
    /// 기만체 하나 (채프 구름 / 플레어). 물리 엔진 없이 직접 이동: 투하 속도 → 강한 공기 저항으로 금방 멈춤(채프는 거의 즉시).
    ///   · 채프: 레이더 반사(RadarStrength, m² 상당)가 0.25 s 만에 피었다가 수명 동안 줄어듦. 속도가 금방 0 → 도플러상 "멈춘 물체"
    ///     → 표적이 빔 기동(접근 속도 ≈ 0)할 때 겹쳐야 레이더가 넘어감.
    ///   · 플레어: 열(HeatStrength)이 즉시 최대 → 연소 시간 동안 감소. 중력으로 떨어짐.
    /// 레이더(RadarSensor) · IR 탐색기(MissileController)가 All 목록을 훑는다.
    /// </summary>
    public sealed class Countermeasure : MonoBehaviour
    {
        public CountermeasureType type;
        public Faction faction;
        public float lifetime = 4f;
        [Tooltip("채프: 최대 반사 면적 (m²) / 플레어: 최대 열 세기 (전투기 = 1)")]
        public float peakStrength = 60f;
        [Tooltip("공기 저항 (1/s) — 속도가 e^(-drag·t)로 줄어듦")]
        public float drag = 3f;
        public float gravity = 9.81f;

        static readonly List<Countermeasure> all = new List<Countermeasure>();
        public static IReadOnlyList<Countermeasure> All => all;

        public Vector3 Velocity { get; private set; }
        public Vector3 Position => transform.position;
        public float Age { get; private set; }
        public bool Alive => this != null && Age < lifetime;

        /// <summary>지금 세기 0..peak (채프: 반사 면적 · 플레어: 열).</summary>
        public float Strength
        {
            get
            {
                float k = Age / Mathf.Max(lifetime, 0.01f);
                if (k >= 1f) return 0f;
                if (type == CountermeasureType.Chaff)
                {
                    float bloom = Mathf.Clamp01(Age / 0.25f);
                    return peakStrength * bloom * (1f - k);
                }
                return peakStrength * (1f - k * k);
            }
        }

        public float RadarStrength => type == CountermeasureType.Chaff ? Strength : 0f;
        public float HeatStrength => type == CountermeasureType.Flare ? Strength : 0f;

        ParticleSystem cloud;
        Transform flareDot;
        Material dotMat;

        /// <summary>기만체 투하.</summary>
        public static Countermeasure Spawn(CountermeasureType type, Faction faction, Vector3 pos, Vector3 velocity)
        {
            var go = new GameObject(type == CountermeasureType.Chaff ? "Chaff" : "Flare");
            go.transform.position = pos;
            var c = go.AddComponent<Countermeasure>();
            c.type = type;
            c.faction = faction;
            c.Velocity = velocity;
            if (type == CountermeasureType.Chaff) { c.lifetime = 5f; c.peakStrength = 60f; c.drag = 6f; c.gravity = 1.5f; }
            else { c.lifetime = 3.5f; c.peakStrength = 4f; c.drag = 1.2f; c.gravity = 9.81f; }
            c.BuildLook();
            return c;
        }

        void OnEnable() => all.Add(this);
        void OnDisable() => all.Remove(this);

        void FixedUpdate()
        {
            float dt = Time.fixedDeltaTime;
            Age += dt;
            Velocity = Velocity * Mathf.Exp(-drag * dt) + Vector3.down * gravity * dt;
            transform.position += Velocity * dt;
            if (Age >= lifetime)
            {
                enabled = false;   // 목록에서 빠짐 (연기는 잠깐 남음)
                if (cloud != null) cloud.Stop(true, ParticleSystemStopBehavior.StopEmitting);
                if (flareDot != null) flareDot.gameObject.SetActive(false);
                Destroy(gameObject, 3f);
            }
        }

        void Update()
        {
            if (flareDot == null || dotMat == null) return;
            // 플레어 불빛: 세기에 따라 깜빡이며 어두워짐, 멀리서도 점으로 보이게 거리 비례 최소 크기
            float k = Mathf.Clamp01(Strength / Mathf.Max(peakStrength, 0.01f));
            var cam = Camera.main;
            float d = cam != null ? Vector3.Distance(cam.transform.position, transform.position) : 50f;
            float size = Mathf.Max(1.2f, d * 0.004f) * (0.6f + 0.4f * k) * (0.9f + 0.1f * Mathf.Sin(Time.time * 60f));
            flareDot.localScale = Vector3.one * size;
            if (cam != null) flareDot.rotation = cam.transform.rotation;
        }

        void BuildLook()
        {
            if (type == CountermeasureType.Flare)
            {
                var dot = GameObject.CreatePrimitive(PrimitiveType.Quad);
                DestroyImmediate(dot.GetComponent<Collider>());
                dot.name = "FlareGlow";
                dot.transform.SetParent(transform, false);
                var r = dot.GetComponent<MeshRenderer>();
                dotMat = FxMaterials.Glow;
                r.sharedMaterial = dotMat;
                r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                var mpb = new MaterialPropertyBlock();
                mpb.SetColor("_BaseColor", new Color(1f, 0.85f, 0.55f, 1f));
                r.SetPropertyBlock(mpb);
                flareDot = dot.transform;
            }
            // 연기: 채프 = 은빛 구름 / 플레어 = 흰 연기 꼬리 (월드 공간, 상한 낮게)
            var psGo = new GameObject("Smoke");
            psGo.transform.SetParent(transform, false);
            cloud = psGo.AddComponent<ParticleSystem>();
            cloud.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
            var main = cloud.main;
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.maxParticles = type == CountermeasureType.Chaff ? 24 : 60;
            main.startLifetime = type == CountermeasureType.Chaff ? 4f : 2.5f;
            main.startSpeed = type == CountermeasureType.Chaff ? 3f : 0.3f;
            main.startSize = type == CountermeasureType.Chaff ? 3f : 1.2f;
            main.startColor = type == CountermeasureType.Chaff ? new Color(0.8f, 0.82f, 0.86f, 0.35f) : new Color(0.92f, 0.92f, 0.92f, 0.5f);
            var em = cloud.emission;
            if (type == CountermeasureType.Chaff)
            {
                em.rateOverTime = 0f;
                em.SetBursts(new[] { new ParticleSystem.Burst(0f, 18) });
            }
            else em.rateOverTime = 20f;
            var shape = cloud.shape;
            shape.shapeType = ParticleSystemShapeType.Sphere;
            shape.radius = type == CountermeasureType.Chaff ? 1.5f : 0.1f;
            var sol = cloud.sizeOverLifetime;
            sol.enabled = true;
            sol.size = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.Linear(0f, 1f, 1f, type == CountermeasureType.Chaff ? 5f : 4f));
            var col = cloud.colorOverLifetime;
            col.enabled = true;
            var g = new Gradient();
            g.SetKeys(new[] { new GradientColorKey(Color.white, 0f), new GradientColorKey(Color.white, 1f) },
                      new[] { new GradientAlphaKey(1f, 0f), new GradientAlphaKey(0f, 1f) });
            col.color = g;
            var pr = psGo.GetComponent<ParticleSystemRenderer>();
            pr.sharedMaterial = FxMaterials.Smoke;
            pr.minParticleSize = 0.002f;
            pr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            cloud.Play();
        }
    }
}
