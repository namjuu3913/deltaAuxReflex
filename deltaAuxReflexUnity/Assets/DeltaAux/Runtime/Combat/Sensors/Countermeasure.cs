using System;
using System.Collections.Generic;
using UnityEngine;

namespace DeltaAux.Combat
{
    public enum CountermeasureType { Chaff, Flare }

    /// <summary>
    /// One countermeasure (chaff cloud / flare). Moves directly without the physics engine: ejection velocity → stops quickly from strong drag (chaff almost instantly).
    ///   · chaff: radar return (RadarStrength, ~m²) blooms within 0.25 s then decays over its lifetime. Velocity drops to 0 fast → a "stationary object" in Doppler terms
    ///     → the radar only switches to it if it overlaps while the target beams (closing speed ≈ 0).
    ///   · flare: heat (HeatStrength) peaks immediately → decays over the burn time. Falls under gravity.
    /// Radar (RadarSensor) · IR seekers (MissileController) scan the All list.
    /// </summary>
    public sealed class Countermeasure : MonoBehaviour
    {
        public CountermeasureType type;
        public Faction faction;
        public float lifetime = 4f;
        [Tooltip("Chaff: max radar cross-section (m²) / flare: max heat intensity (fighter = 1)")]
        public float peakStrength = 60f;
        [Tooltip("Air drag (1/s) — velocity decays as e^(-drag·t)")]
        public float drag = 3f;
        public float gravity = 9.81f;

        static readonly List<Countermeasure> all = new List<Countermeasure>();
        public static IReadOnlyList<Countermeasure> All => all;

        public Vector3 Velocity { get; private set; }
        public Vector3 Position => transform.position;
        public float Age { get; private set; }
        public bool Alive => this != null && Age < lifetime;

        /// <summary>Current intensity 0..peak (chaff: RCS · flare: heat).</summary>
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

        /// <summary>Drops a countermeasure.</summary>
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
                enabled = false;   // removed from the list (smoke lingers briefly)
                if (cloud != null) cloud.Stop(true, ParticleSystemStopBehavior.StopEmitting);
                if (flareDot != null) flareDot.gameObject.SetActive(false);
                Destroy(gameObject, 3f);
            }
        }

        void Update()
        {
            if (flareDot == null || dotMat == null) return;
            // flare light: flickers and dims with intensity; minimum size proportional to distance so it stays a visible dot far away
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
            // smoke: chaff = silvery cloud / flare = white smoke trail (world space, low cap)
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
