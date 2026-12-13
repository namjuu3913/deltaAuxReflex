using UnityEngine;
using UnityEngine.Rendering;

namespace DeltaAux.Combat
{
    /// <summary>
    /// Missile smoke trail · nozzle flame (the missile's child "Exhaust").
    ///   Boost   : thick dense smoke (world space, grows and fades over its lifetime) + bright flame + point light
    ///   Sustain : less smoke emission · size · density, smaller flame
    ///   Coast   : new smoke · trail emission stops immediately, flame · light off → a "motor-out missile" is visible to the eye
    ///   Detach  : unparented right before detonation (SetParent(null)) → emitted smoke · trail linger for lingerTime, then self-destruct
    /// Long-range visibility: minimum on-screen smoke particle size (minParticleSize); trail width · flame size get a floor proportional to camera distance.
    /// VR cost: soft particles off · particle cap · no shadows · distance-based emission (constant density even for fast missiles).
    /// </summary>
    public sealed class MissileExhaustFx : MonoBehaviour
    {
        public ExhaustSettings settings = new ExhaustSettings();
        public ParticleSystem smoke;
        public TrailRenderer trail;
        public Transform plume;
        public Light plumeLight;

        static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");
        MotorPhase phase = MotorPhase.Boost;
        bool detached;
        MeshRenderer plumeRenderer;
        MaterialPropertyBlock mpb;
        float flicker;

        public MotorPhase Phase => phase;
        public bool Detached => detached;
        public bool Emitting => smoke != null && smoke.emission.enabled && smoke.isEmitting;

        /// <summary>Creates smoke · trail · flame in code (when there is no prefab). Nozzle = rear end of the missile.</summary>
        public static MissileExhaustFx Build(Transform missile, float nozzleZ, ExhaustSettings s)
        {
            var go = new GameObject("Exhaust");
            go.transform.SetParent(missile, false);
            go.transform.localPosition = new Vector3(0f, 0f, nozzleZ);
            var fx = go.AddComponent<MissileExhaustFx>();
            fx.settings = s ?? new ExhaustSettings();
            fx.CreateParts();
            return fx;
        }

        /// <summary>Creates only the missing parts (fine if the prefab has some of them).</summary>
        /// <param name="smokeMat">Material asset when building the prefab in the editor (at runtime, leave empty for FxMaterials).</param>
        public void CreateParts(Material smokeMat = null, Material glowMat = null)
        {
            var s = settings;
            if (smokeMat == null && Application.isPlaying) smokeMat = FxMaterials.Smoke;
            if (glowMat == null && Application.isPlaying) glowMat = FxMaterials.Glow;
            if (smoke == null)
            {
                var sg = new GameObject("Smoke");
                sg.transform.SetParent(transform, false);
                smoke = sg.AddComponent<ParticleSystem>();
                smoke.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                var main = smoke.main;
                main.simulationSpace = ParticleSystemSimulationSpace.World;
                main.startLifetime = new ParticleSystem.MinMaxCurve(s.smokeLifetime * 0.8f, s.smokeLifetime);
                main.startSpeed = new ParticleSystem.MinMaxCurve(0.5f, 2f);
                main.startSize = s.boostSmokeSize;
                main.startRotation = new ParticleSystem.MinMaxCurve(0f, Mathf.PI * 2f);
                main.startColor = s.boostSmokeColor;
                main.maxParticles = s.maxParticles;
                main.gravityModifier = -0.002f;   // rises very slightly
                main.playOnAwake = false;
                main.scalingMode = ParticleSystemScalingMode.Shape;
                var em = smoke.emission;
                em.rateOverTime = 0f;
                em.rateOverDistance = s.boostSmokePerMeter;
                var shape = smoke.shape;
                shape.shapeType = ParticleSystemShapeType.Sphere;
                shape.radius = 0.2f;
                var sol = smoke.sizeOverLifetime;
                sol.enabled = true;
                var grow = new AnimationCurve(new Keyframe(0f, 1f), new Keyframe(0.15f, 0.45f * s.smokeGrowth), new Keyframe(1f, s.smokeGrowth));
                sol.size = new ParticleSystem.MinMaxCurve(1f, grow);
                var col = smoke.colorOverLifetime;
                col.enabled = true;
                var g = new Gradient();
                g.SetKeys(new[] { new GradientColorKey(new Color(1f, 0.95f, 0.85f), 0f), new GradientColorKey(Color.white, 0.08f), new GradientColorKey(Color.white, 1f) },
                          new[] { new GradientAlphaKey(1f, 0f), new GradientAlphaKey(0.7f, 0.3f), new GradientAlphaKey(0f, 1f) });
                col.color = g;
                var noise = smoke.noise;   // dispersed by wind (low quality, 1 octave)
                noise.enabled = true;
                noise.strength = 0.6f;
                noise.frequency = 0.08f;
                noise.octaveCount = 1;
                noise.quality = ParticleSystemNoiseQuality.Low;
                var pr = sg.GetComponent<ParticleSystemRenderer>();
                pr.sharedMaterial = smokeMat;
                pr.renderMode = ParticleSystemRenderMode.Billboard;
                pr.minParticleSize = s.minScreenSize;
                pr.maxParticleSize = 4f;
                pr.shadowCastingMode = ShadowCastingMode.Off;
                pr.receiveShadows = false;
                pr.sortMode = ParticleSystemSortMode.None;
            }
            if (trail == null)
            {
                var tg = new GameObject("Trail");
                tg.transform.SetParent(transform, false);
                trail = tg.AddComponent<TrailRenderer>();
                trail.time = s.trailTime;
                trail.minVertexDistance = 8f;
                trail.widthMultiplier = s.trailWidth;
                trail.widthCurve = new AnimationCurve(new Keyframe(0f, 0.4f), new Keyframe(0.1f, 1f), new Keyframe(1f, 2.5f));
                var g = new Gradient();
                g.SetKeys(new[] { new GradientColorKey(s.trailColor, 0f), new GradientColorKey(s.trailColor, 1f) },
                          new[] { new GradientAlphaKey(s.trailColor.a, 0f), new GradientAlphaKey(s.trailColor.a * 0.6f, 0.4f), new GradientAlphaKey(0f, 1f) });
                trail.colorGradient = g;
                trail.sharedMaterial = smokeMat;
                trail.shadowCastingMode = ShadowCastingMode.Off;
                trail.receiveShadows = false;
                trail.alignment = LineAlignment.View;
                trail.textureMode = LineTextureMode.Stretch;
                trail.numCapVertices = 0;
                trail.autodestruct = false;
            }
            if (plume == null)
            {
                var pg = GameObject.CreatePrimitive(PrimitiveType.Quad);
                DestroyImmediate(pg.GetComponent<Collider>());   // immediately: Destroy lingers until the end of the frame and gets caught by physics
                pg.name = "Plume";
                pg.transform.SetParent(transform, false);
                pg.transform.localPosition = new Vector3(0f, 0f, -0.3f);
                var r = pg.GetComponent<MeshRenderer>();
                r.sharedMaterial = glowMat;
                r.shadowCastingMode = ShadowCastingMode.Off;
                r.receiveShadows = false;
                plume = pg.transform;
            }
            if (plumeLight == null && s.pointLight)
            {
                var lg = new GameObject("PlumeLight");
                lg.transform.SetParent(transform, false);
                lg.transform.localPosition = new Vector3(0f, 0f, -1f);
                plumeLight = lg.AddComponent<Light>();
                plumeLight.type = LightType.Point;
                plumeLight.color = s.plumeColor;
                plumeLight.range = s.lightRange;
                plumeLight.intensity = s.lightIntensity;
                plumeLight.shadows = LightShadows.None;
                plumeLight.renderMode = LightRenderMode.ForceVertex;   // without per-pixel light cost
            }
            if (Application.isPlaying) Init();
        }

        /// <summary>On launch: start emitting in the boost state.</summary>
        public void Init()
        {
            plumeRenderer = plume != null ? plume.GetComponent<MeshRenderer>() : null;
            mpb = new MaterialPropertyBlock();
            SetPhase(MotorPhase.Boost, true);
            if (smoke != null) smoke.Play(true);
        }

        /// <summary>Changes smoke · trail · flame to match the propulsion phase.</summary>
        public void SetPhase(MotorPhase p, bool force = false)
        {
            if (!force && p == phase) return;
            phase = p;
            var s = settings;
            if (smoke != null)
            {
                var em = smoke.emission;
                var main = smoke.main;
                switch (p)
                {
                    case MotorPhase.Boost:
                        em.enabled = true;
                        em.rateOverDistance = s.boostSmokePerMeter;
                        main.startSize = new ParticleSystem.MinMaxCurve(s.boostSmokeSize * 0.8f, s.boostSmokeSize * 1.2f);
                        main.startColor = s.boostSmokeColor;
                        break;
                    case MotorPhase.Sustain:
                        em.enabled = true;
                        em.rateOverDistance = s.sustainSmokePerMeter;
                        main.startSize = new ParticleSystem.MinMaxCurve(s.sustainSmokeSize * 0.8f, s.sustainSmokeSize * 1.2f);
                        main.startColor = s.sustainSmokeColor;
                        break;
                    default:
                        em.enabled = false;   // burnout — no new smoke (already emitted smoke stays in the world)
                        break;
                }
            }
            if (trail != null)
            {
                trail.emitting = p != MotorPhase.Coast;
                trail.widthMultiplier = p == MotorPhase.Boost ? s.trailWidth : s.trailWidth * 0.55f;
            }
            if (plume != null) plume.gameObject.SetActive(p != MotorPhase.Coast);
            if (plumeLight != null)
            {
                plumeLight.enabled = p != MotorPhase.Coast;
                plumeLight.intensity = p == MotorPhase.Boost ? s.lightIntensity : s.lightIntensity * 0.4f;
            }
        }

        void LateUpdate()
        {
            if (detached) return;
            var cam = Camera.main;
            if (cam == null) return;
            float d = Vector3.Distance(cam.transform.position, transform.position);
            var s = settings;
            if (trail != null && trail.emitting)
            {
                float baseW = phase == MotorPhase.Boost ? s.trailWidth : s.trailWidth * 0.55f;
                trail.widthMultiplier = Mathf.Max(baseW, d * s.trailMinAngularWidth);
            }
            if (plume != null && plume.gameObject.activeSelf && mpb != null)
            {
                flicker = 0.85f + 0.15f * Mathf.PerlinNoise(Time.time * 25f, GetInstanceID() * 0.01f);
                float size = phase == MotorPhase.Boost ? s.boostPlumeSize : s.sustainPlumeSize;
                size = Mathf.Max(size, d * s.plumeMinAngularSize) * flicker;
                plume.localScale = new Vector3(size, size, size);
                plume.rotation = Quaternion.LookRotation(plume.position - cam.transform.position, cam.transform.up);   // billboard
                if (plumeRenderer != null)
                {
                    var c = s.plumeColor;
                    c.a *= phase == MotorPhase.Boost ? 1f : 0.7f;
                    mpb.SetColor(BaseColorId, c);
                    plumeRenderer.SetPropertyBlock(mpb);
                }
            }
        }

        /// <summary>
        /// Right before detonation · impact: detach from the parent and leave it in the world. New emission stops, and once the emitted smoke and trail
        /// have faded naturally (lingerTime) the object is destroyed.
        /// </summary>
        public void Detach()
        {
            if (detached) return;
            detached = true;
            transform.SetParent(null, true);
            if (smoke != null) smoke.Stop(true, ParticleSystemStopBehavior.StopEmitting);
            if (trail != null) trail.emitting = false;
            if (plume != null) plume.gameObject.SetActive(false);
            if (plumeLight != null) plumeLight.enabled = false;
            float linger = settings.lingerTime;
            if (smoke != null) linger = Mathf.Max(linger, smoke.main.startLifetime.constantMax);
            if (trail != null) linger = Mathf.Max(linger, trail.time);
            Destroy(gameObject, linger + 0.5f);
        }
    }
}
