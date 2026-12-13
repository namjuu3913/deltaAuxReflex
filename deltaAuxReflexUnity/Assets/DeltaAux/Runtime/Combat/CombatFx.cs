using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>
    /// Combat visuals (no external assets): mesh · material for drawing rounds, explosion spheres, beams (railgun trails).
    /// Put one in the scene and link the materials (Build Flight Test Scene creates it).
    /// If missing, it creates itself with URP Unlit on first use (for tests · empty scenes).
    /// </summary>
    public sealed class CombatFx : MonoBehaviour
    {
        [Tooltip("Rounds (Unlit with GPU instancing)")]
        public Material bulletMaterial;
        [Tooltip("Explosion spheres (transparent Unlit)")]
        public Material explosionMaterial;
        [Tooltip("Beams — railgun trails (transparent Unlit)")]
        public Material beamMaterial;
        [Tooltip("Missile smoke · chaff (URP Particles/Unlit alpha, soft particles off) — created in code if empty")]
        public Material smokeMaterial;
        [Tooltip("Nozzle flame · flares · tracers (URP Particles/Unlit additive) — created in code if empty")]
        public Material glowMaterial;

        static CombatFx instance;
        static Mesh sphereMesh, cubeMesh;

        public static CombatFx Instance
        {
            get
            {
                if (instance != null) return instance;
                instance = FindFirstObjectByType<CombatFx>();
                if (instance == null) instance = new GameObject("CombatFx (auto)").AddComponent<CombatFx>();
                instance.EnsureMaterials();
                return instance;
            }
        }

        public static Mesh SphereMesh => sphereMesh != null ? sphereMesh : sphereMesh = PrimitiveMesh(PrimitiveType.Sphere);
        public static Mesh CubeMesh => cubeMesh != null ? cubeMesh : cubeMesh = PrimitiveMesh(PrimitiveType.Cube);

        static Mesh PrimitiveMesh(PrimitiveType t)
        {
            var go = GameObject.CreatePrimitive(t);
            var m = go.GetComponent<MeshFilter>().sharedMesh;
            Destroy(go);
            return m;
        }

        void Awake()
        {
            if (instance == null) instance = this;
            EnsureMaterials();
        }

        void EnsureMaterials()
        {
            if (bulletMaterial == null) bulletMaterial = MakeUnlit(new Color(1f, 0.85f, 0.4f), false);
            if (explosionMaterial == null) explosionMaterial = MakeUnlit(new Color(1f, 0.6f, 0.2f, 0.9f), true);
            if (beamMaterial == null) beamMaterial = MakeUnlit(new Color(0.55f, 0.9f, 1f, 1f), true);
        }

        /// <summary>URP Unlit material (alpha blend if transparent). The editor builder uses the same function.</summary>
        public static Material MakeUnlit(Color color, bool transparent)
        {
            var shader = Shader.Find("Universal Render Pipeline/Unlit") ?? Shader.Find("Unlit/Color");
            var m = new Material(shader) { enableInstancing = true };
            if (transparent && m.HasProperty("_Surface"))
            {
                m.SetFloat("_Surface", 1f);
                m.SetFloat("_Blend", 0f);
                m.SetFloat("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.SrcAlpha);
                m.SetFloat("_DstBlend", (float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                m.SetFloat("_ZWrite", 0f);
                m.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
                m.renderQueue = (int)UnityEngine.Rendering.RenderQueue.Transparent;
            }
            if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", color);
            else m.color = color;
            return m;
        }

        /// <summary>An explosion effect happened (position, size endScale) — for explosion sounds. Flashes called with sound:false (muzzle flash etc.) are excluded.</summary>
        public static event System.Action<Vector3, float> Exploded;

        /// <summary>A glowing sphere that grows and fades (Godot HomingMissile._spawn_explosion).</summary>
        public static void Explosion(Vector3 pos, Color color, float endScale = 6f, float time = 0.35f, bool sound = true)
        {
            if (sound) Exploded?.Invoke(pos, endScale);
            var fx = Instance;
            var go = new GameObject("Explosion");
            go.transform.position = pos;
            go.AddComponent<MeshFilter>().sharedMesh = SphereMesh;
            var r = go.AddComponent<MeshRenderer>();
            r.sharedMaterial = fx.explosionMaterial;
            r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            go.AddComponent<FadeScaleFx>().Init(color, Vector3.one * 2f, Vector3.one * endScale * 2f, time);
        }

        /// <summary>Beam (railgun trail): from → to with width, thinning and fading over time.</summary>
        public static void Beam(Vector3 from, Vector3 to, Color color, float width = 0.35f, float time = 0.35f)
        {
            float len = Vector3.Distance(from, to);
            if (len < 0.1f) return;
            var fx = Instance;
            var go = new GameObject("LaserBeam");
            go.transform.SetPositionAndRotation((from + to) * 0.5f, Quaternion.LookRotation(to - from));
            go.AddComponent<MeshFilter>().sharedMesh = CubeMesh;
            var r = go.AddComponent<MeshRenderer>();
            r.sharedMaterial = fx.beamMaterial;
            r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            go.AddComponent<FadeScaleFx>().Init(color, new Vector3(width, width, len), new Vector3(width * 0.2f, width * 0.2f, len), time);
        }
    }

}
