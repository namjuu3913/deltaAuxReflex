using UnityEngine;
using DeltaAux.Input;

namespace DeltaAux.Flight
{
    /// <summary>
    /// Terrain render load control (attach to the map root — applies to all Terrains below; with applyToAllTerrains, also other terrains in the same scene).
    /// Changing the preset or values in the Inspector during play applies immediately → turn items off one by one to find what is heavy.
    ///   GPU: terrain shader (inside basemapDistance = 10 layers in 3 passes) > tree · grass overdraw (alpha test) > shadows
    ///   CPU: tree · rock instance count (treeDistance · fullLodTrees) > terrain LOD (pixelError)
    /// </summary>
    [ExecuteAlways]
    public sealed class TerrainPerformance : MonoBehaviour
    {
        public enum Preset { Low, Medium, High, Custom }

        [Tooltip("Unless Custom, overwrites the values below with the preset")]
        public Preset preset = Preset.Medium;

        [Tooltip("Apply to every Terrain in the same scene, not just those under this object (separate terrains such as heightmap maps get the same settings)")]
        public bool applyToAllTerrains = true;

        [Tooltip("Hide all tree · cactus · rock instances and grass + disable their colliders (terrain assets untouched — turning it off shows them again)")]
        public bool removeVegetation = true;

        [Header("Terrain mesh")]
        [Tooltip("Higher = fewer terrain polygons (lighter)")]
        [Range(1f, 20f)] public float pixelError = 8f;
        [Tooltip("Key GPU cost: within this distance, 10 layers are blended in 3 passes (+ distant blending texture). Beyond it, one composite texture in 1 pass")]
        public float basemapDistance = 500f;

        [Header("Trees / rocks (tree instances)")]
        public bool drawTrees = true;
        public float treeDistance = 1200f;
        [Tooltip("Trees beyond this distance are flat billboards")]
        public float treeBillboardDistance = 150f;
        [Tooltip("Max number of trees drawn as meshes")]
        public int fullLodTrees = 60;

        [Header("Grass (details)")]
        public bool drawGrass = true;
        public float grassDistance = 60f;
        [Range(0f, 1f)] public float grassDensity = 0.2f;

        [Header("Shadows")]
        public bool terrainCastsShadows = false;

        /// <summary>Diagnostic stage (cycled with F12 during play): which toggle drops the GPU time.</summary>
        public enum DebugStage { Normal, NoGrass, NoTrees, NoTreesNoGrass, NoTerrainAtAll }
        public DebugStage debugStage = DebugStage.Normal;
        [Tooltip("Show GPU · CPU frame times at the top left during play")]
        public bool showTimings = true;

        readonly FrameTiming[] timings = new FrameTiming[1];
        float gpuMs, cpuMs;
        bool gpuSupported;

        void Update()
        {
            if (!Application.isPlaying) return;
            if (KeyBindings.Pressed(KeyBindings.TerrainDebug))
            {
                debugStage = (DebugStage)(((int)debugStage + 1) % 5);
                Apply();
                Debug.Log($"[DeltaAux] Terrain debug: {debugStage}");
            }
            FrameTimingManager.CaptureFrameTimings();
            if (FrameTimingManager.GetLatestTimings(1, timings) > 0)
            {
                gpuSupported = timings[0].gpuFrameTime > 0.0;
                gpuMs = Mathf.Lerp(gpuMs, (float)timings[0].gpuFrameTime, 0.1f);
                cpuMs = Mathf.Lerp(cpuMs, (float)timings[0].cpuFrameTime, 0.1f);
            }
            else cpuMs = Mathf.Lerp(cpuMs, Time.unscaledDeltaTime * 1000f, 0.1f);
        }

        void OnGUI()
        {
            if (!Application.isPlaying || !showTimings) return;
            string gpu = gpuSupported ? $"GPU {gpuMs:0.0} ms" : "GPU n/a (Player Settings > Frame Timing Stats)";
            GUI.Label(new Rect(10, 10, 700, 24), $"<b>TERRAIN</b> {preset} / {debugStage}   {gpu}   CPU {cpuMs:0.0} ms   [{KeyBindings.Describe(KeyBindings.TerrainDebug)} next stage]",
                new GUIStyle(GUI.skin.label) { richText = true, fontSize = 14 });
        }

        void OnEnable() => Apply();
        void OnValidate() => Apply();

        public void SetPreset(Preset p)
        {
            preset = p;
            Apply();
        }

        void ApplyPreset()
        {
            switch (preset)
            {
                case Preset.Low:
                    pixelError = 12f; basemapDistance = 250f;
                    drawTrees = true; treeDistance = 600f; treeBillboardDistance = 60f; fullLodTrees = 20;
                    drawGrass = false; grassDistance = 0f; grassDensity = 0f;
                    terrainCastsShadows = false;
                    break;
                case Preset.Medium:
                    pixelError = 8f; basemapDistance = 500f;
                    drawTrees = true; treeDistance = 1200f; treeBillboardDistance = 150f; fullLodTrees = 60;
                    drawGrass = true; grassDistance = 60f; grassDensity = 0.2f;
                    terrainCastsShadows = true;   // canyon wall shadows (depth only, relatively cheap)
                    break;
                case Preset.High:
                    pixelError = 4f; basemapDistance = 1500f;
                    drawTrees = true; treeDistance = 2500f; treeBillboardDistance = 250f; fullLodTrees = 300;
                    drawGrass = true; grassDistance = 120f; grassDensity = 0.35f;
                    terrainCastsShadows = true;
                    break;
            }
        }

        Terrain[] Terrains()
        {
            if (!applyToAllTerrains || !gameObject.scene.IsValid()) return GetComponentsInChildren<Terrain>(true);
            var all = FindObjectsByType<Terrain>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            return System.Array.FindAll(all, t => t.gameObject.scene == gameObject.scene);
        }

        public void Apply()
        {
            if (preset != Preset.Custom) ApplyPreset();
            foreach (var t in Terrains())
            {
                bool trees = !removeVegetation && drawTrees && debugStage != DebugStage.NoTrees && debugStage != DebugStage.NoTreesNoGrass && debugStage != DebugStage.NoTerrainAtAll;
                bool grass = !removeVegetation && drawGrass && debugStage != DebugStage.NoGrass && debugStage != DebugStage.NoTreesNoGrass && debugStage != DebugStage.NoTerrainAtAll;
                t.drawHeightmap = debugStage != DebugStage.NoTerrainAtAll;
                t.heightmapPixelError = pixelError;
                t.basemapDistance = basemapDistance;
                t.drawTreesAndFoliage = trees || grass;
                t.treeDistance = trees ? treeDistance : 0f;
                t.treeBillboardDistance = treeBillboardDistance;
                t.treeCrossFadeLength = Mathf.Min(30f, treeBillboardDistance * 0.2f);
                t.treeMaximumFullLODCount = fullLodTrees;
                t.detailObjectDistance = grass ? grassDistance : 0f;
                t.detailObjectDensity = grass ? grassDensity : 0f;
                t.shadowCastingMode = terrainCastsShadows
                    ? UnityEngine.Rendering.ShadowCastingMode.On : UnityEngine.Rendering.ShadowCastingMode.Off;
                t.drawInstanced = true;
#if UNITY_EDITOR
                // tree colliders (no runtime API → serialized value; also applied to builds when the scene is saved)
                var col = t.GetComponent<TerrainCollider>();
                if (col != null)
                {
                    var so = new UnityEditor.SerializedObject(col);
                    var prop = so.FindProperty("m_EnableTreeColliders");
                    if (prop != null && prop.boolValue != !removeVegetation)
                    {
                        prop.boolValue = !removeVegetation;
                        so.ApplyModifiedPropertiesWithoutUndo();
                    }
                }
#endif
            }
        }
    }
}
