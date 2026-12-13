using UnityEngine;
using UnityEngine.Rendering;

namespace DeltaAux.Combat
{
    /// <summary>
    /// 연기 · 화염 · 기만체용 저비용 재질 (URP Particles/Unlit, 소프트 파티클 끔 — Quest VR 대응).
    /// CombatFx에 재질 에셋이 연결돼 있으면 그것을 (빌드에서 셰이더가 빠지지 않게 — 메뉴 DeltaAux → Combat → Build Missile Assets),
    /// 없으면 처음 쓸 때 코드로 만든다 (테스트 · 빈 씬).
    /// </summary>
    public static class FxMaterials
    {
        static Material smoke, glow;
        static Texture2D softDot;

        /// <summary>알파 블렌드 연기 (흰 원형 · 가장자리 부드러움).</summary>
        public static Material Smoke
        {
            get
            {
                var fx = CombatFx.Instance;
                if (fx.smokeMaterial != null) return fx.smokeMaterial;
                return smoke != null ? smoke : smoke = Make(false);
            }
        }

        /// <summary>가산 블렌드 발광 (노즐 화염 · 플레어 · 예광탄).</summary>
        public static Material Glow
        {
            get
            {
                var fx = CombatFx.Instance;
                if (fx.glowMaterial != null) return fx.glowMaterial;
                return glow != null ? glow : glow = Make(true);
            }
        }

        /// <summary>64×64 원형 그라데이션 (가운데 1 → 가장자리 0).</summary>
        public static Texture2D SoftDot
        {
            get
            {
                if (softDot != null) return softDot;
                const int n = 64;
                softDot = new Texture2D(n, n, TextureFormat.RGBA32, true) { name = "SoftDot", wrapMode = TextureWrapMode.Clamp };
                var px = new Color32[n * n];
                for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    float dx = (x + 0.5f) / n * 2f - 1f, dy = (y + 0.5f) / n * 2f - 1f;
                    float r = Mathf.Sqrt(dx * dx + dy * dy);
                    float a = Mathf.Clamp01(1f - r);
                    a = a * a * (3f - 2f * a);
                    px[y * n + x] = new Color32(255, 255, 255, (byte)(a * 255f));
                }
                softDot.SetPixels32(px);
                softDot.Apply(true);
                return softDot;
            }
        }

        /// <summary>URP 파티클 재질 (additive = 가산). 에디터 메뉴도 같은 함수로 에셋을 만든다.</summary>
        public static Material Make(bool additive, Texture tex = null)
        {
            var shader = Shader.Find("Universal Render Pipeline/Particles/Unlit")
                         ?? Shader.Find("Universal Render Pipeline/Unlit")
                         ?? Shader.Find("Sprites/Default");
            var m = new Material(shader) { name = additive ? "FxGlow" : "FxSmoke", enableInstancing = true };
            var t = tex != null ? tex : SoftDot;
            if (m.HasProperty("_BaseMap")) m.SetTexture("_BaseMap", t);
            if (m.HasProperty("_MainTex")) m.SetTexture("_MainTex", t);
            if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", Color.white);
            if (m.HasProperty("_Surface"))
            {
                m.SetFloat("_Surface", 1f);
                m.SetFloat("_Blend", additive ? 2f : 0f);
                m.SetFloat("_SrcBlend", (float)(additive ? BlendMode.SrcAlpha : BlendMode.SrcAlpha));
                m.SetFloat("_DstBlend", (float)(additive ? BlendMode.One : BlendMode.OneMinusSrcAlpha));
                m.SetFloat("_ZWrite", 0f);
                m.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            }
            // VR 비용: 소프트 파티클 · 카메라 페이드 · 왜곡 끔
            if (m.HasProperty("_SoftParticlesEnabled")) m.SetFloat("_SoftParticlesEnabled", 0f);
            if (m.HasProperty("_CameraFadingEnabled")) m.SetFloat("_CameraFadingEnabled", 0f);
            if (m.HasProperty("_DistortionEnabled")) m.SetFloat("_DistortionEnabled", 0f);
            m.DisableKeyword("_SOFTPARTICLES_ON");
            m.DisableKeyword("_FADING_ON");
            m.DisableKeyword("_DISTORTION_ON");
            m.renderQueue = (int)RenderQueue.Transparent;
            return m;
        }
    }
}
