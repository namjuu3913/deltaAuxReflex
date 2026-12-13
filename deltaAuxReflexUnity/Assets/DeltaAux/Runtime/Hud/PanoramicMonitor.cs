using UnityEngine;

namespace DeltaAux.Hud
{
    /// <summary>
    /// 360° all-around monitor — a sphere of radius (default 3.5 m) around the pilot with the PanoramicMonitor shader on its inner face.
    /// This object's origin = the pilot's eye, +Z = nose (fixed to the cockpit).
    ///
    /// As a scene object it is visible in the editor too ([ExecuteAlways]) → the reference screen for placing UI canvases on the monitor.
    /// The look (vertical panel edge lines · dome · angle gauges · color · window glass etc.) is edited in the material.
    /// Runtime values (tunnel vision · hit · glitch · warning ripple · UI textures) go through a MaterialPropertyBlock,
    /// so the material asset is never touched (values changed during play are not saved to the asset).
    /// </summary>
    [ExecuteAlways]
    [RequireComponent(typeof(MeshFilter), typeof(MeshRenderer))]
    public sealed class PanoramicMonitor : MonoBehaviour
    {
        public const string ShaderName = "DeltaAux/PanoramicMonitor";

        [Min(0.5f)] public float radius = 3.5f;
        [Range(8, 128)] public int longitudeSegments = 64;
        [Range(4, 64)] public int latitudeSegments = 32;
        [Tooltip("Monitor look material (empty = temporary material from the shader)")]
        public Material material;
        [Tooltip("Drawn after the scene UI canvases on the monitor (hit effects · AR markers over the UI)")]
        public int sortingOrder = 10;

        [Tooltip("Brightness of all UI on the monitor (prevents night glare) — shared by instruments · angle gauges · markers · reticle")]
        [Range(0.05f, 1.5f)] public float uiBrightness = 0.5f;

        public static readonly int HudBrightnessId = Shader.PropertyToID("_HudBrightness");

        [Header("Live (filled by CockpitDisplay)")]
        [Range(0f, 1f)] public float warnWave;
        [Range(0f, 1f)] public float glitch;
        [Tooltip("Hit ripple decay (1/s)")]
        public float hitDecay = 0.9f;
        [Tooltip("Hit glitch decay (1/s)")]
        public float hitGlitchDecay = 2.2f;

        public static readonly int HitId = Shader.PropertyToID("_Hit");
        public static readonly int GlitchId = Shader.PropertyToID("_Glitch");
        public static readonly int WarnWaveId = Shader.PropertyToID("_WarnWave");

        /// <summary>Hit ripple (1 → 0).</summary>
        public float HitPulse { get; private set; }
        /// <summary>Momentary hit glitch (1 → 0) — the larger of this and glitch is used.</summary>
        public float HitGlitch { get; private set; }
        /// <summary>Glitch actually sent to the shader.</summary>
        public float EffectiveGlitch => Mathf.Max(glitch, HitGlitch);
        /// <summary>Runtime values (textures · window positions · effects) — here instead of the material.</summary>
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
                mesh.hideFlags = HideFlags.DontSave;   // rebuilt every time (not saved in the scene)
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
                    else Debug.LogWarning($"[PanoramicMonitor] {ShaderName} shader not found — monitor effects off");
                }
                m = tempMat;
            }
            mr.sharedMaterial = m;
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            mr.receiveShadows = false;
            mr.sortingOrder = sortingOrder;
            mr.enabled = m != null;
        }

        /// <summary>Hit — strength 0..1 (ripple · momentary glitch).</summary>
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
            Shader.SetGlobalFloat(HudBrightnessId, uiBrightness);   // the MonitorUI shader (scene UI · markers) uses the same value
            if (mr == null) return;
            var b = Block;
            b.SetFloat(HitId, HitPulse);
            b.SetFloat(GlitchId, EffectiveGlitch);
            b.SetFloat(WarnWaveId, warnWave);
            mr.SetPropertyBlock(b);
        }

        /// <summary>UV sphere (outward normals). The eye is inside, so the inner face is always what is visible.</summary>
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
