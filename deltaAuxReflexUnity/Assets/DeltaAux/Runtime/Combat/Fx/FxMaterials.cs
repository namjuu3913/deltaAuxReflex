using UnityEngine;
using UnityEngine.Rendering;

namespace DeltaAux.Combat
{
    /// <summary>
    /// Low-cost materials for smoke · fire · countermeasures (URP Particles/Unlit, soft particles off — for Quest VR).
    /// Uses the material assets linked in CombatFx if present (so shaders are not stripped from builds — menu DeltaAux → Combat → Build Missile Assets),
    /// otherwise creates them in code on first use (tests · empty scenes).
    /// </summary>
    public static class FxMaterials
    {
        static Material smoke, glow;
        static Texture2D softDot;

        /// <summary>Alpha-blended smoke (white circle · soft edges).</summary>
        public static Material Smoke
        {
            get
            {
                var fx = CombatFx.Instance;
                if (fx.smokeMaterial != null) return fx.smokeMaterial;
                return smoke != null ? smoke : smoke = Make(false);
            }
        }

        /// <summary>Additive glow (nozzle flame · flares · tracers).</summary>
        public static Material Glow
        {
            get
            {
                var fx = CombatFx.Instance;
                if (fx.glowMaterial != null) return fx.glowMaterial;
                return glow != null ? glow : glow = Make(true);
            }
        }

        /// <summary>64×64 radial gradient (center 1 → edge 0).</summary>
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

        /// <summary>URP particle material (additive = additive blend). The editor menu builds assets with the same function.</summary>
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
            // VR cost: soft particles · camera fade · distortion off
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
