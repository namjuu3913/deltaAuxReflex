using UnityEngine;
using UnityEngine.Rendering;

namespace DeltaAux.Combat
{
    /// <summary>
    /// 미사일 후연 · 노즐 화염 (미사일의 자식 "Exhaust").
    ///   Boost   : 굵고 짙은 연기 (월드 공간, 수명 동안 커지며 옅어짐) + 밝은 화염 + 점광원
    ///   Sustain : 연기 방출량 · 크기 · 진하기 감소, 화염 작아짐
    ///   Coast   : 새 연기 · 트레일 방출 즉시 중단, 화염 · 광원 끔 → "모터가 꺼진 미사일"이 눈으로 보임
    ///   Detach  : 기폭 직전 부모 해제(SetParent(null)) → 뿜어 둔 연기 · 트레일이 lingerTime 동안 남았다가 스스로 삭제
    /// 원거리 시인성: 연기 입자 최소 화면 크기(minParticleSize), 트레일 폭 · 화염 크기를 카메라 거리에 비례해 하한 보정.
    /// VR 비용: 소프트 파티클 끔 · 입자 상한 · 그림자 없음 · 거리 기반 방출(빠른 미사일도 일정 밀도).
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

        /// <summary>코드로 연기 · 트레일 · 화염을 만든다 (프리팹이 없을 때). 노즐 = 미사일 뒤끝.</summary>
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

        /// <summary>빠진 부품만 만든다 (프리팹에 일부만 있어도 됨).</summary>
        /// <param name="smokeMat">에디터에서 프리팹을 만들 때 재질 에셋 (런타임은 비워 두면 FxMaterials).</param>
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
                main.gravityModifier = -0.002f;   // 아주 약간 떠오름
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
                var noise = smoke.noise;   // 바람에 흩어짐 (저품질 1옥타브)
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
                DestroyImmediate(pg.GetComponent<Collider>());   // 즉시: Destroy는 프레임 끝까지 남아 물리에 잡힘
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
                plumeLight.renderMode = LightRenderMode.ForceVertex;   // 픽셀 광원 비용 없이
            }
            if (Application.isPlaying) Init();
        }

        /// <summary>발사 시: 부스트 상태로 방출 시작.</summary>
        public void Init()
        {
            plumeRenderer = plume != null ? plume.GetComponent<MeshRenderer>() : null;
            mpb = new MaterialPropertyBlock();
            SetPhase(MotorPhase.Boost, true);
            if (smoke != null) smoke.Play(true);
        }

        /// <summary>추진 단계에 맞춰 연기 · 트레일 · 화염 바꿈.</summary>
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
                        em.enabled = false;   // 연소 종료 — 새 연기 없음 (이미 뿜은 연기는 월드에 남음)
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
                plume.rotation = Quaternion.LookRotation(plume.position - cam.transform.position, cam.transform.up);   // 빌보드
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
        /// 기폭 · 명중 직전: 부모에서 떼어 월드에 남김. 새 방출은 멈추고, 이미 뿜은 연기와 트레일은
        /// 자연스럽게 사라진 뒤(lingerTime) 오브젝트 삭제.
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
