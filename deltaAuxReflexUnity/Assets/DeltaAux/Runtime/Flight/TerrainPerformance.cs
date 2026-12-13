using UnityEngine;
using DeltaAux.Input;

namespace DeltaAux.Flight
{
    /// <summary>
    /// 지형 렌더 부하 조절 (지도 루트에 붙임 — 아래 모든 Terrain에 적용, applyToAllTerrains면 같은 씬의 다른 지형도).
    /// 플레이 중 Inspector에서 preset이나 값을 바꾸면 바로 반영 → 어느 항목이 무거운지 하나씩 꺼 보며 확인.
    ///   GPU: 지형 셰이더(basemapDistance 안쪽 = 레이어 10장 3패스) > 나무 · 풀 겹침(알파 테스트) > 그림자
    ///   CPU: 나무 · 바위 인스턴스 수(treeDistance · fullLodTrees) > 지형 LOD(pixelError)
    /// </summary>
    [ExecuteAlways]
    public sealed class TerrainPerformance : MonoBehaviour
    {
        public enum Preset { Low, Medium, High, Custom }

        [Tooltip("Custom이 아니면 아래 값을 프리셋으로 덮어씀")]
        public Preset preset = Preset.Medium;

        [Tooltip("이 오브젝트 아래만이 아니라 같은 씬의 모든 Terrain에 적용 (하이트맵 지도 등 따로 있는 지형도 같은 설정)")]
        public bool applyToAllTerrains = true;

        [Tooltip("나무 · 선인장 · 바위 인스턴스 · 풀을 전부 안 그림 + 그 충돌체도 끔 (지형 에셋은 그대로 — 끄면 다시 보임)")]
        public bool removeVegetation = true;

        [Header("Terrain mesh")]
        [Tooltip("클수록 지형 폴리곤이 적음 (가벼움)")]
        [Range(1f, 20f)] public float pixelError = 8f;
        [Tooltip("GPU 부하 핵심: 이 거리 안은 레이어 10장을 3패스로 섞어 그림 (+ 원거리 블렌딩 텍스처). 밖은 합성 텍스처 1장 1패스")]
        public float basemapDistance = 500f;

        [Header("Trees / rocks (나무 인스턴스)")]
        public bool drawTrees = true;
        public float treeDistance = 1200f;
        [Tooltip("이 거리 밖 나무는 평면 빌보드")]
        public float treeBillboardDistance = 150f;
        [Tooltip("메시로 그리는 나무 최대 개수")]
        public int fullLodTrees = 60;

        [Header("Grass (디테일)")]
        public bool drawGrass = true;
        public float grassDistance = 60f;
        [Range(0f, 1f)] public float grassDensity = 0.2f;

        [Header("Shadows")]
        public bool terrainCastsShadows = false;

        /// <summary>진단 단계 (플레이 중 F12로 순환): 무엇을 끄면 GPU 시간이 떨어지는지.</summary>
        public enum DebugStage { Normal, NoGrass, NoTrees, NoTreesNoGrass, NoTerrainAtAll }
        public DebugStage debugStage = DebugStage.Normal;
        [Tooltip("플레이 중 왼쪽 위에 GPU · CPU 프레임 시간 표시")]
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
            GUI.Label(new Rect(10, 10, 700, 24), $"<b>TERRAIN</b> {preset} / {debugStage}   {gpu}   CPU {cpuMs:0.0} ms   [{KeyBindings.Describe(KeyBindings.TerrainDebug)} 다음 단계]",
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
                    terrainCastsShadows = true;   // 협곡 벽 그림자 (깊이만 그려서 비교적 가벼움)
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
                // 나무 충돌체 (런타임 API 없음 → 직렬화 값; 씬 저장 시 빌드에도 반영)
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
