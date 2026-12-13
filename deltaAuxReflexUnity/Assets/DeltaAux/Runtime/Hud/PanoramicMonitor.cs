using UnityEngine;

namespace DeltaAux.Hud
{
    /// <summary>
    /// 360° 전방위 모니터 — 조종사를 감싸는 반경 radius(기본 3.5 m) 구, 안쪽 면에 PanoramicMonitor 셰이더.
    /// 이 오브젝트의 원점 = 조종사 눈, +Z = 기수 (콕핏에 고정).
    ///
    /// 씬 오브젝트로 두면 에디터에서도 보인다 ([ExecuteAlways]) → 모니터 위 UI 캔버스를 배치할 때 기준 화면.
    /// 모양(세로 패널 경계 선 · 돔 · 각도계 · 색 · 창 유리 등)은 재질(material)에서 고친다.
    /// 실행 중에 바뀌는 값(터널비전 · 피격 · 글리치 · 경고 파동 · UI 텍스처)은 MaterialPropertyBlock으로 넣어
    /// 재질 에셋은 건드리지 않는다 (재생 중 바뀐 값이 에셋에 저장되지 않음).
    /// </summary>
    [ExecuteAlways]
    [RequireComponent(typeof(MeshFilter), typeof(MeshRenderer))]
    public sealed class PanoramicMonitor : MonoBehaviour
    {
        public const string ShaderName = "DeltaAux/PanoramicMonitor";

        [Min(0.5f)] public float radius = 3.5f;
        [Range(8, 128)] public int longitudeSegments = 64;
        [Range(4, 64)] public int latitudeSegments = 32;
        [Tooltip("모니터 모양 재질 (비우면 셰이더로 임시 재질)")]
        public Material material;
        [Tooltip("모니터 위 씬 UI 캔버스보다 나중에 그림 (피격 효과 · AR 마커가 UI 위로)")]
        public int sortingOrder = 10;

        [Tooltip("모니터 위 모든 UI 밝기 (야간 눈부심 방지) — 계기판 · 각도계 · 마커 · 조준선 공통")]
        [Range(0.05f, 1.5f)] public float uiBrightness = 0.5f;

        public static readonly int HudBrightnessId = Shader.PropertyToID("_HudBrightness");

        [Header("Live (CockpitDisplay가 채움)")]
        [Range(0f, 1f)] public float warnWave;
        [Range(0f, 1f)] public float glitch;
        [Tooltip("피격 파동 감쇠 (1/s)")]
        public float hitDecay = 0.9f;
        [Tooltip("피격 순간 글리치 감쇠 (1/s)")]
        public float hitGlitchDecay = 2.2f;

        public static readonly int HitId = Shader.PropertyToID("_Hit");
        public static readonly int GlitchId = Shader.PropertyToID("_Glitch");
        public static readonly int WarnWaveId = Shader.PropertyToID("_WarnWave");

        /// <summary>피격 파동 (1 → 0).</summary>
        public float HitPulse { get; private set; }
        /// <summary>피격 순간 글리치 (1 → 0) — glitch와 큰 쪽이 실제 값.</summary>
        public float HitGlitch { get; private set; }
        /// <summary>셰이더에 실제로 넣은 글리치.</summary>
        public float EffectiveGlitch => Mathf.Max(glitch, HitGlitch);
        /// <summary>실행 중 값 (텍스처 · 창 위치 · 효과) — 재질 대신 여기에.</summary>
        public MaterialPropertyBlock Block => block ??= new MaterialPropertyBlock();
        public Material Material => mr != null ? mr.sharedMaterial : null;

        Mesh mesh;
        MeshRenderer mr;
        MaterialPropertyBlock block;
        Material tempMat;
        float builtRadius = -1f;

        void OnEnable()
        {
            mr = GetComponent<MeshRenderer>();
            Rebuild();
        }

        void OnValidate()
        {
            if (isActiveAndEnabled) Rebuild();
        }

        void OnDestroy()
        {
            if (mesh != null) DestroyImmediate(mesh);
            if (tempMat != null) DestroyImmediate(tempMat);
        }

        void Rebuild()
        {
            if (mesh == null || !Mathf.Approximately(builtRadius, radius))
            {
                if (mesh != null) DestroyImmediate(mesh);
                mesh = BuildSphere(radius, longitudeSegments, latitudeSegments);
                mesh.hideFlags = HideFlags.DontSave;   // 매번 만들어 씀 (씬에 저장 안 함)
                builtRadius = radius;
            }
            GetComponent<MeshFilter>().sharedMesh = mesh;
            var m = material;
            if (m == null)
            {
                if (tempMat == null)
                {
                    var sh = Shader.Find(ShaderName);
                    if (sh != null) tempMat = new Material(sh) { name = "PanoramicMonitor (temp)", hideFlags = HideFlags.DontSave };
                    else Debug.LogWarning($"[PanoramicMonitor] {ShaderName} 셰이더 없음 — 모니터 효과 꺼짐");
                }
                m = tempMat;
            }
            mr.sharedMaterial = m;
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            mr.receiveShadows = false;
            mr.sortingOrder = sortingOrder;
            mr.enabled = m != null;
        }

        /// <summary>피격 — strength 0..1 (파동 · 순간 글리치).</summary>
        public void Hit(float strength)
        {
            strength = Mathf.Clamp01(strength);
            HitPulse = Mathf.Max(HitPulse, strength);
            HitGlitch = Mathf.Max(HitGlitch, strength);
        }

        void LateUpdate()
        {
            if (Application.isPlaying)
            {
                float dt = Time.deltaTime;
                HitPulse = Mathf.Max(HitPulse - dt * hitDecay, 0f);
                HitGlitch = Mathf.Max(HitGlitch - dt * hitGlitchDecay, 0f);
            }
            Shader.SetGlobalFloat(HudBrightnessId, uiBrightness);   // MonitorUI 셰이더(씬 UI · 마커)도 같은 값
            if (mr == null) return;
            var b = Block;
            b.SetFloat(HitId, HitPulse);
            b.SetFloat(GlitchId, EffectiveGlitch);
            b.SetFloat(WarnWaveId, warnWave);
            mr.SetPropertyBlock(b);
        }

        /// <summary>UV 구 (바깥쪽 법선). 눈이 안에 있으므로 보이는 건 늘 안쪽 면.</summary>
        public static Mesh BuildSphere(float r, int lonSeg, int latSeg)
        {
            var m = new Mesh { name = "PanoramicSphere" };
            int cols = lonSeg + 1, rows = latSeg + 1;
            var v = new Vector3[cols * rows];
            var n = new Vector3[v.Length];
            var uv = new Vector2[v.Length];
            for (int y = 0; y < rows; y++)
            {
                float lat = Mathf.Lerp(-90f, 90f, (float)y / latSeg) * Mathf.Deg2Rad;
                for (int x = 0; x < cols; x++)
                {
                    float lon = Mathf.Lerp(-180f, 180f, (float)x / lonSeg) * Mathf.Deg2Rad;
                    var d = new Vector3(Mathf.Cos(lat) * Mathf.Sin(lon), Mathf.Sin(lat), Mathf.Cos(lat) * Mathf.Cos(lon));
                    int i = y * cols + x;
                    v[i] = d * r;
                    n[i] = d;
                    uv[i] = new Vector2((float)x / lonSeg, (float)y / latSeg);
                }
            }
            var tri = new int[lonSeg * latSeg * 6];
            int k = 0;
            for (int y = 0; y < latSeg; y++)
                for (int x = 0; x < lonSeg; x++)
                {
                    int a = y * cols + x, b = a + 1, c = a + cols, e = c + 1;
                    tri[k++] = a; tri[k++] = c; tri[k++] = e;
                    tri[k++] = a; tri[k++] = e; tri[k++] = b;
                }
            m.vertices = v;
            m.normals = n;
            m.uv = uv;
            m.triangles = tri;
            m.RecalculateBounds();
            return m;
        }
    }
}
