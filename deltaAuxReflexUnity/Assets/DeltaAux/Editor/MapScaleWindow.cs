using System.Collections.Generic;
using System.IO;
using DeltaAux.Flight;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace DeltaAux.EditorTools
{
    /// <summary>
    /// 지금 조립된 지도 전체(하이트맵 지도 + 캐니언 + 물)를 그대로 N배 (DeltaAux > Map > Scale Whole Map...).
    ///   · Unity 지형은 Transform 스케일을 무시 → TerrainData 복사본(Assets/DeltaAux/Terrain/Scaled/)의 size를 키워 바꿔 끼움 (원본 에셋은 그대로)
    ///   · 기준점 = PlayerShip 아래 지면 — 기체 위치 · 지면 위 고도는 그대로, 나머지가 그 점을 중심으로 늘어남
    ///   · 지형 사이 상대 위치도 같은 배율 → 이미 맞춘 이음매(Join)는 그대로 맞음
    ///   · 지도 전체에 한 장 깔린 레이어(위성 색 등)는 tileSize도 같이 키운 복사본, 반복 디테일 텍스처(바위 · 모래)는 그대로 (m당 밀도 유지)
    ///   · 물: 위치와 가로 · 세로 크기, 캐니언 원거리 색 지도(FixFarMap)도 다시
    ///   · Placed Enemies: 수평 위치를 같은 배율로, 지면 위 높이는 유지 (SAM은 지면에)
    ///   · 하이트맵 지도가 *_joined면 원본도 같이 키운 복사본을 만들어 둠 → 키운 뒤에도 Join · Refit Seam이 그대로 동작
    /// 주의: Use Canyon Map을 다시 실행하면 캐니언은 원본 8 km로 돌아감.
    /// </summary>
    public sealed class MapScaleWindow : EditorWindow
    {
        const string OutDir = "Assets/DeltaAux/Terrain/Scaled";

        float horizontal = 2.5f, vertical = 2.5f;
        bool uniform = true;

        [MenuItem("DeltaAux/Map/Scale Whole Map...")]
        static void Open()
        {
            var w = GetWindow<MapScaleWindow>("Scale Map");
            w.minSize = new Vector2(360f, 220f);
        }

        void OnGUI()
        {
            EditorGUILayout.LabelField("지도 전체 배율", EditorStyles.boldLabel);
            horizontal = Mathf.Max(0.1f, EditorGUILayout.FloatField(new GUIContent("Horizontal ×", "가로 · 세로 (X · Z)"), horizontal));
            uniform = EditorGUILayout.Toggle(new GUIContent("Vertical = Horizontal", "켜면 모양 그대로 (산 · 협곡 깊이도 같은 배율)"), uniform);
            using (new EditorGUI.DisabledScope(uniform))
                vertical = Mathf.Max(0.1f, EditorGUILayout.FloatField(new GUIContent("Vertical ×", "높이 (Y)"), uniform ? horizontal : vertical));
            if (uniform) vertical = horizontal;

            var b = MapBounds(out int n);
            if (n > 0)
                EditorGUILayout.HelpBox($"지금 지형 {n}장, 약 {b.size.x / 1000f:0.0} × {b.size.z / 1000f:0.0} km, 높이 차 {b.size.y:0} m\n" +
                                        $"→ 약 {b.size.x * horizontal / 1000f:0.0} × {b.size.z * horizontal / 1000f:0.0} km, 높이 차 {b.size.y * vertical:0} m", MessageType.None);
            EditorGUILayout.Space();
            using (new EditorGUI.DisabledScope(n == 0 || EditorApplication.isPlaying))
                if (GUILayout.Button("Scale Map", GUILayout.Height(30f))) Scale(horizontal, vertical);
            EditorGUILayout.HelpBox("하이트맵 해상도는 그대로라 지면 샘플 간격도 같은 배율로 넓어집니다. 원점에서 15 km 넘게 날면 float 정밀도로 화면이 떨릴 수 있습니다.", MessageType.Info);
        }

        static List<GameObject> MapRoots()
        {
            var roots = new List<GameObject>();
            foreach (var go in EditorSceneManager.GetActiveScene().GetRootGameObjects())
                if (go.GetComponentInChildren<Terrain>(true) != null || go.GetComponentInChildren<WaterSurface>(true) != null)
                    roots.Add(go);
            return roots;
        }

        static Bounds MapBounds(out int count)
        {
            count = 0;
            var b = new Bounds();
            foreach (var root in MapRoots())
                foreach (var t in root.GetComponentsInChildren<Terrain>(false))
                {
                    if (t.terrainData == null) continue;
                    if (count++ == 0) b = new Bounds(t.GetPosition(), Vector3.zero);
                    b.Encapsulate(t.GetPosition());
                    b.Encapsulate(t.GetPosition() + t.terrainData.size);
                }
            return b;
        }

        static void Scale(float k, float kv)
        {
            var roots = MapRoots();
            var allTerrains = new List<Terrain>();
            foreach (var r in roots) allTerrains.AddRange(r.GetComponentsInChildren<Terrain>(true));
            if (allTerrains.Count == 0) return;
            if (!EditorUtility.DisplayDialog("Scale Map",
                    $"지형 {allTerrains.Count}장과 물 · 적을 가로 ×{k:0.##}, 높이 ×{kv:0.##}로 키웁니다.\n" +
                    $"TerrainData 복사본은 {OutDir}에 저장 (원본은 그대로). 씬 변경은 Undo 가능.", "키우기", "취소"))
                return;

            // 기준점: 기체 아래 지면 (없으면 지도 가운데 바닥)
            var ship = GameObject.Find("PlayerShip");
            var mb = MapBounds(out _);
            Vector3 pivot = new Vector3(mb.center.x, mb.min.y, mb.center.z);
            if (ship != null)
            {
                Vector3 sp = ship.transform.position;
                float? agl = GroundProbe.AltitudeAgl(sp);
                pivot = agl != null ? new Vector3(sp.x, sp.y - agl.Value, sp.z) : new Vector3(sp.x, mb.min.y, sp.z);
            }
            Vector3 S = new Vector3(k, kv, k);
            Vector3 About(Vector3 p) => pivot + Vector3.Scale(p - pivot, S);

            // 적: 지금 지면 위 높이 기억
            var enemies = new List<(Transform t, float? agl)>();
            var placed = GameObject.Find("Placed Enemies");
            if (placed != null)
                foreach (Transform c in placed.transform)
                {
                    bool sam = c.GetComponentInChildren<Combat.SamSite>(true) != null;
                    float? agl = GroundProbe.AltitudeAgl(c.position);
                    enemies.Add((c, agl == null ? (float?)null : sam ? 0f : Mathf.Max(agl.Value, 0f)));
                }

            string suffix = $"_x{k:0.##}" + (Mathf.Approximately(k, kv) ? "" : $"y{kv:0.##}");
            if (!AssetDatabase.IsValidFolder(OutDir)) AssetDatabase.CreateFolder(Path.GetDirectoryName(OutDir).Replace('\\', '/'), Path.GetFileName(OutDir));
            var dataMap = new Dictionary<TerrainData, TerrainData>();
            var layerMap = new Dictionary<TerrainLayer, TerrainLayer>();

            try
            {
                AssetDatabase.StartAssetEditing();
                int i = 0;
                foreach (var t in allTerrains)
                {
                    EditorUtility.DisplayProgressBar("Scale Map", $"지형 데이터 복사 ({t.name})", (float)i++ / allTerrains.Count);
                    if (t.terrainData != null && !dataMap.ContainsKey(t.terrainData))
                        dataMap[t.terrainData] = ScaledCopy(t.terrainData, suffix);
                }
            }
            finally
            {
                AssetDatabase.StopAssetEditing();
                EditorUtility.ClearProgressBar();
            }
            // StopAssetEditing 뒤에 다시 불러서 size · 레이어 적용 (편집 중엔 복사본이 아직 임포트 전)
            var finalMap = new Dictionary<TerrainData, TerrainData>();
            foreach (var kv2 in dataMap) finalMap[kv2.Key] = FinishCopy(kv2.Value, k, kv, suffix, layerMap);
            // 하이트맵 *_joined의 원본도 키운 복사본 (Join · Refit Seam이 원본에서 다시 복사하므로)
            foreach (var src in dataMap.Keys)
            {
                string p = AssetDatabase.GetAssetPath(src);
                if (!p.EndsWith("_joined.asset")) continue;
                var orig = AssetDatabase.LoadAssetAtPath<TerrainData>(p.Replace("_joined.asset", ".asset"));
                if (orig != null && !dataMap.ContainsKey(orig)) FinishCopy(ScaledCopy(orig, suffix), k, kv, suffix, layerMap);
            }
            AssetDatabase.SaveAssets();

            // 씬: 지도 루트는 기준점 중심으로, 그 아래 지형 · 물은 지역 위치를 배율만큼
            Undo.SetCurrentGroupName("Scale Map");
            foreach (var root in roots)
            {
                Undo.RecordObject(root.transform, "Scale Map");
                root.transform.position = About(root.transform.position);
                if (root.GetComponent<WaterSurface>() != null) root.transform.localScale = Vector3.Scale(root.transform.localScale, new Vector3(k, 1f, k));
                foreach (Transform c in root.transform)
                {
                    if (c.GetComponentInChildren<Terrain>(true) == null && c.GetComponentInChildren<WaterSurface>(true) == null) continue;
                    Undo.RecordObject(c, "Scale Map");
                    c.localPosition = Vector3.Scale(c.localPosition, S);
                    if (c.GetComponent<WaterSurface>() != null) c.localScale = Vector3.Scale(c.localScale, new Vector3(k, 1f, k));
                }
            }
            foreach (var t in allTerrains)
            {
                if (t.terrainData == null || !finalMap.TryGetValue(t.terrainData, out var nd) || nd == null) continue;
                Undo.RecordObject(t, "Scale Map");
                t.terrainData = nd;
                var col = t.GetComponent<TerrainCollider>();
                if (col != null) { Undo.RecordObject(col, "Scale Map"); col.terrainData = nd; }
            }

            var canyon = CanyonMapMenu.FindInactive("Canyon Map");
            if (canyon != null) CanyonMapMenu.FixFarMap(canyon);
            foreach (var root in roots)
            {
                var perf = root.GetComponent<TerrainPerformance>();
                if (perf != null) perf.Apply();
            }

            // 적: 수평은 배율, 높이는 새 지면 + 기억한 높이
            int snapped = 0;
            foreach (var (t, agl) in enemies)
            {
                Undo.RecordObject(t, "Scale Map");
                Vector3 p = t.position;
                Vector3 np = About(p);
                np.y = p.y;
                float? now = GroundProbe.AltitudeAgl(np);
                if (agl != null && now != null) { np.y += agl.Value - now.Value; snapped++; }
                else np.y = About(p).y;
                t.position = np;
            }

            CanyonMapMenu.PutMapOnWorldLayer(false);
            EditorSceneManager.MarkSceneDirty(EditorSceneManager.GetActiveScene());
            var nb = MapBounds(out _);
            Debug.Log($"[DeltaAux] 지도 ×{k:0.##} (높이 ×{kv:0.##}) — 약 {nb.size.x / 1000f:0.0} × {nb.size.z / 1000f:0.0} km, 지형 데이터 {finalMap.Count}장 → {OutDir}. " +
                      $"적 {snapped}/{enemies.Count}개 지면 맞춤. 씬을 저장하세요 (Ctrl+S).");
        }

        static string NewPath(TerrainData src, string suffix)
        {
            string name = Path.GetFileNameWithoutExtension(AssetDatabase.GetAssetPath(src));
            if (name.EndsWith("_joined")) name = name.Substring(0, name.Length - "_joined".Length) + suffix + "_joined";
            else name += suffix;
            return $"{OutDir}/{name}.asset";
        }

        /// <summary>복사만 (StartAssetEditing 안). 반환값은 경로를 담은 원본 — FinishCopy에서 새 경로로 불러옴.</summary>
        static TerrainData ScaledCopy(TerrainData src, string suffix)
        {
            string dst = NewPath(src, suffix);
            AssetDatabase.DeleteAsset(dst);
            if (!AssetDatabase.CopyAsset(AssetDatabase.GetAssetPath(src), dst))
                Debug.LogError($"[DeltaAux] {dst} 복사 실패");
            return src;
        }

        static TerrainData FinishCopy(TerrainData src, float k, float kv, string suffix, Dictionary<TerrainLayer, TerrainLayer> layerMap)
        {
            var data = AssetDatabase.LoadAssetAtPath<TerrainData>(NewPath(src, suffix));
            if (data == null) return null;
            Vector3 s = src.size;
            data.size = new Vector3(s.x * k, s.y * kv, s.z * k);

            // 지도 전체에 한 장 깔린 레이어 (tileSize ≈ 지형 크기) → tileSize 키운 복사본
            var layers = data.terrainLayers;
            bool changed = false;
            for (int i = 0; i < layers.Length; i++)
            {
                var l = layers[i];
                if (l == null) continue;
                bool wholeMap = Mathf.Abs(l.tileSize.x - s.x) < s.x * 0.02f && Mathf.Abs(l.tileSize.y - s.z) < s.z * 0.02f;
                if (!wholeMap) continue;
                if (!layerMap.TryGetValue(l, out var nl))
                {
                    nl = Object.Instantiate(l);
                    string lp = AssetDatabase.GetAssetPath(l);
                    string lname = string.IsNullOrEmpty(lp) ? l.name : Path.GetFileNameWithoutExtension(lp);
                    string path = $"{OutDir}/{lname}{suffix}.terrainlayer";
                    nl.name = lname + suffix;
                    nl.tileSize = l.tileSize * k;
                    nl.tileOffset = l.tileOffset * k;
                    AssetDatabase.DeleteAsset(path);
                    AssetDatabase.CreateAsset(nl, path);
                    layerMap[l] = nl;
                }
                layers[i] = nl;
                changed = true;
            }
            if (changed) data.terrainLayers = layers;
            EditorUtility.SetDirty(data);
            return data;
        }
    }
}
