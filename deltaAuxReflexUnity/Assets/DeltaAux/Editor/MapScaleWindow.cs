using System.Collections.Generic;
using System.IO;
using DeltaAux.Flight;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace DeltaAux.EditorTools
{
    /// <summary>
    /// Scales the whole assembled map (heightmap map + canyon + water) by N as-is (DeltaAux > Map > Scale Whole Map...).
    ///   · Unity terrain ignores Transform scale → swaps in TerrainData copies (Assets/DeltaAux/Terrain/Scaled/) with a larger size (original assets untouched)
    ///   · pivot = the ground under PlayerShip — ship position · altitude above ground unchanged, everything else stretches around that point
    ///   · relative positions between terrains scale by the same factor → seams already matched (Join) still match
    ///   · layers laid once over the whole map (satellite color etc.) get copies with tileSize scaled too; repeating detail textures (rock · sand) stay as-is (density per m kept)
    ///   · water: position and width · length, and the canyon far color map (FixFarMap) again
    ///   · Placed Enemies: horizontal positions scaled by the same factor, height above ground kept (SAMs on the ground)
    ///   · if the heightmap map is *_joined, a scaled copy of the original is made too → Join · Refit Seam keep working after scaling
    /// Note: running Use Canyon Map again resets the canyon to the original 8 km.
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
            EditorGUILayout.LabelField("Whole map scale", EditorStyles.boldLabel);
            horizontal = Mathf.Max(0.1f, EditorGUILayout.FloatField(new GUIContent("Horizontal ×", "width · length (X · Z)"), horizontal));
            uniform = EditorGUILayout.Toggle(new GUIContent("Vertical = Horizontal", "on = keeps the shape (mountain · canyon depth scale by the same factor)"), uniform);
            using (new EditorGUI.DisabledScope(uniform))
                vertical = Mathf.Max(0.1f, EditorGUILayout.FloatField(new GUIContent("Vertical ×", "height (Y)"), uniform ? horizontal : vertical));
            if (uniform) vertical = horizontal;

            var b = MapBounds(out int n);
            if (n > 0)
                EditorGUILayout.HelpBox($"Currently {n} terrain(s), about {b.size.x / 1000f:0.0} × {b.size.z / 1000f:0.0} km, height range {b.size.y:0} m\n" +
                                        $"→ about {b.size.x * horizontal / 1000f:0.0} × {b.size.z * horizontal / 1000f:0.0} km, height range {b.size.y * vertical:0} m", MessageType.None);
            EditorGUILayout.Space();
            using (new EditorGUI.DisabledScope(n == 0 || EditorApplication.isPlaying))
                if (GUILayout.Button("Scale Map", GUILayout.Height(30f))) Scale(horizontal, vertical);
            EditorGUILayout.HelpBox("Heightmap resolution stays the same, so the ground sample spacing widens by the same factor. Flying more than 15 km from the origin may cause jitter from float precision.", MessageType.Info);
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
                    $"Scales {allTerrains.Count} terrain(s) plus water · enemies horizontally ×{k:0.##}, height ×{kv:0.##}.\n" +
                    $"TerrainData copies are saved in {OutDir} (originals untouched). Scene changes can be undone.", "Scale", "Cancel"))
                return;

            // pivot: the ground under the ship (otherwise the bottom of the map center)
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

            // enemies: remember the current height above ground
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
                    EditorUtility.DisplayProgressBar("Scale Map", $"Copying terrain data ({t.name})", (float)i++ / allTerrains.Count);
                    if (t.terrainData != null && !dataMap.ContainsKey(t.terrainData))
                        dataMap[t.terrainData] = ScaledCopy(t.terrainData, suffix);
                }
            }
            finally
            {
                AssetDatabase.StopAssetEditing();
                EditorUtility.ClearProgressBar();
            }
            // reload after StopAssetEditing to apply size · layers (copies are not imported yet while editing)
            var finalMap = new Dictionary<TerrainData, TerrainData>();
            foreach (var kv2 in dataMap) finalMap[kv2.Key] = FinishCopy(kv2.Value, k, kv, suffix, layerMap);
            // scaled copies of the originals of heightmap *_joined too (Join · Refit Seam copy again from the originals)
            foreach (var src in dataMap.Keys)
            {
                string p = AssetDatabase.GetAssetPath(src);
                if (!p.EndsWith("_joined.asset")) continue;
                var orig = AssetDatabase.LoadAssetAtPath<TerrainData>(p.Replace("_joined.asset", ".asset"));
                if (orig != null && !dataMap.ContainsKey(orig)) FinishCopy(ScaledCopy(orig, suffix), k, kv, suffix, layerMap);
            }
            AssetDatabase.SaveAssets();

            // scene: the map root around the pivot, terrains · water below it scaled in local position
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

            // enemies: horizontal scaled, height = new ground + remembered height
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
            Debug.Log($"[DeltaAux] Map ×{k:0.##} (height ×{kv:0.##}) — about {nb.size.x / 1000f:0.0} × {nb.size.z / 1000f:0.0} km, {finalMap.Count} terrain data → {OutDir}. " +
                      $"{snapped}/{enemies.Count} enemies snapped to the ground. Save the scene (Ctrl+S).");
        }

        static string NewPath(TerrainData src, string suffix)
        {
            string name = Path.GetFileNameWithoutExtension(AssetDatabase.GetAssetPath(src));
            if (name.EndsWith("_joined")) name = name.Substring(0, name.Length - "_joined".Length) + suffix + "_joined";
            else name += suffix;
            return $"{OutDir}/{name}.asset";
        }

        /// <summary>Copy only (inside StartAssetEditing). Returns the original holding the path — FinishCopy loads it from the new path.</summary>
        static TerrainData ScaledCopy(TerrainData src, string suffix)
        {
            string dst = NewPath(src, suffix);
            AssetDatabase.DeleteAsset(dst);
            if (!AssetDatabase.CopyAsset(AssetDatabase.GetAssetPath(src), dst))
                Debug.LogError($"[DeltaAux] Failed to copy {dst}");
            return src;
        }

        static TerrainData FinishCopy(TerrainData src, float k, float kv, string suffix, Dictionary<TerrainLayer, TerrainLayer> layerMap)
        {
            var data = AssetDatabase.LoadAssetAtPath<TerrainData>(NewPath(src, suffix));
            if (data == null) return null;
            Vector3 s = src.size;
            data.size = new Vector3(s.x * k, s.y * kv, s.z * k);

            // layers laid once over the whole map (tileSize ≈ terrain size) → copy with tileSize scaled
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
