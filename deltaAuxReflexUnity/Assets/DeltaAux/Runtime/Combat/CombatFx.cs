using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>
    /// 전투 연출 (외부 에셋 없음): 탄 그리기용 메시·재질, 폭발 구체, 광선 (레일건 궤적).
    /// 씬에 하나 두고 재질을 연결한다 (Build Flight Test Scene이 만들어 줌).
    /// 없으면 처음 쓸 때 URP Unlit으로 스스로 만든다 (테스트 · 빈 씬용).
    /// </summary>
    public sealed class CombatFx : MonoBehaviour
    {
        [Tooltip("탄 (GPU 인스턴싱 켠 Unlit)")]
        public Material bulletMaterial;
        [Tooltip("폭발 구체 (투명 Unlit)")]
        public Material explosionMaterial;
        [Tooltip("광선 — 레일건 궤적 (투명 Unlit)")]
        public Material beamMaterial;
        [Tooltip("미사일 연기 · 채프 (URP Particles/Unlit 알파, 소프트 파티클 끔) — 비우면 코드로 만듦")]
        public Material smokeMaterial;
        [Tooltip("노즐 화염 · 플레어 · 예광탄 (URP Particles/Unlit 가산) — 비우면 코드로 만듦")]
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

        /// <summary>URP Unlit 재질 (투명이면 알파 블렌드). 에디터 빌더도 같은 함수를 쓴다.</summary>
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

        /// <summary>폭발 연출이 났음 (위치, 크기 endScale) — 폭발음용. sound:false로 부른 섬광(포구 화염 등)은 제외.</summary>
        public static event System.Action<Vector3, float> Exploded;

        /// <summary>발광 구체가 커지며 사라짐 (Godot HomingMissile._spawn_explosion).</summary>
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

        /// <summary>광선 (레일건 궤적): from → to 굵기 width, time 동안 가늘어지며 사라짐.</summary>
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
