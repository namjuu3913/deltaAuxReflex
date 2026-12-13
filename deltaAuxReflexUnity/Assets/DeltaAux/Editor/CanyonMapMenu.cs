using System.Collections.Generic;
using System.Linq;
using DeltaAux.Flight;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace DeltaAux.EditorTools
{
    /// <summary>
    /// Map swap: puts the 4 terrain tiles of the CanyonEnvironment asset (2×2, about 8 × 8 km) into the current scene (FlightTest).
    ///   · built directly from the TerrainData assets without opening the demo scene (avoids the demo's tree culling script swapping terrain data for a runtime copy)
    ///   · the map center goes under PlayerShip, with the center ground Clearance below the ship
    ///   · the previous "Map Terrain" (heightmap terrain) is not deleted but disabled — re-enabled via the revert menu
    ///   · enemies under "Placed Enemies" are moved onto the new ground (keeping their height over the old ground, SAM sites right on the ground)
    /// Tree · grass distances and terrain LOD are adjusted for flight (the demo values are for ground-level first person).
    /// </summary>
    public static class CanyonMapMenu
    {
        const string Root = "Canyon Map";
        const string OldTerrain = "Map Terrain";
        const string TerrainDir = "Assets/CanyonEnvironment/Terrain";
        const string MaterialPath = "Assets/CanyonEnvironment/Materials/TerrainMaterial.mat";
        const float Clearance = 300f;

        [MenuItem("DeltaAux/Map/Use Canyon Map")]
        static void UseCanyon()
        {
            if (EditorApplication.isPlaying) { EditorUtility.DisplayDialog("Canyon Map", "Stop play mode before running this.", "OK"); return; }

            var tiles = new TerrainData[2, 2];
            for (int x = 0; x < 2; x++)
                for (int z = 0; z < 2; z++)
                {
                    tiles[x, z] = AssetDatabase.LoadAssetAtPath<TerrainData>($"{TerrainDir}/WC_Terrain_{x}_{z}.asset");
                    if (tiles[x, z] == null)
                    {
                        EditorUtility.DisplayDialog("Canyon Map", $"{TerrainDir}/WC_Terrain_{x}_{z}.asset not found. Import the CanyonEnvironment asset.", "OK");
                        return;
                    }
                }
            var mat = AssetDatabase.LoadAssetAtPath<Material>(MaterialPath);

            // enemies' height over the previous ground (measured while the old terrain is enabled)
            var enemies = new List<(Transform t, float agl)>();
            var placed = GameObject.Find("Placed Enemies");
            if (placed != null)
                foreach (Transform c in placed.transform)
                {
                    bool sam = c.GetComponentInChildren<Combat.SamSite>(true) != null;
                    float agl = sam ? 0f : GroundProbe.AltitudeAgl(c.position) ?? 40f;
                    enemies.Add((c, Mathf.Max(agl, 0f)));
                }

            var old = FindInactive(Root);
            if (old != null) Undo.DestroyObjectImmediate(old);
            var oldMap = FindInactive(OldTerrain);
            if (oldMap != null)
            {
                Undo.RecordObject(oldMap, "Use Canyon Map");
                oldMap.SetActive(false);
            }

            var root = new GameObject(Root);
            Undo.RegisterCreatedObjectUndo(root, "Use Canyon Map");
            Vector3 size = tiles[0, 0].size;
            var terrains = new Terrain[2, 2];
            for (int x = 0; x < 2; x++)
                for (int z = 0; z < 2; z++)
                {
                    var go = Terrain.CreateTerrainGameObject(tiles[x, z]);
                    go.name = $"Canyon_{x}_{z}";
                    go.transform.SetParent(root.transform, false);
                    go.transform.localPosition = new Vector3(x * size.x, 0f, z * size.z);
                    go.isStatic = true;
                    var t = go.GetComponent<Terrain>();
                    if (mat != null) t.materialTemplate = mat;
                    t.allowAutoConnect = true;
                    terrains[x, z] = t;
                }
            for (int x = 0; x < 2; x++)
                for (int z = 0; z < 2; z++)
                    terrains[x, z].SetNeighbors(
                        x > 0 ? terrains[x - 1, z] : null, z < 1 ? terrains[x, z + 1] : null,
                        x < 1 ? terrains[x + 1, z] : null, z > 0 ? terrains[x, z - 1] : null);

            // render load: trees · grass · LOD via TerrainPerformance (default Medium, try changing it in the Inspector during play)
            root.AddComponent<TerrainPerformance>().Apply();

            // map center under the ship (center = the corner where the four tiles meet)
            var ship = GameObject.Find("PlayerShip");
            Vector3 p = ship != null ? ship.transform.position : Vector3.zero;
            float center = tiles[1, 1].GetInterpolatedHeight(0f, 0f);
            root.transform.position = new Vector3(p.x - size.x, p.y - Clearance - center, p.z - size.z);
            FixFarMap(root);
            WaterMenu.AddCanyonWater(root);   // water at the same level as the demo
            PutMapOnWorldLayer(false);        // so collision avoidance · rounds · line of sight see the terrain

            // enemies onto the new ground
            int outside = 0;
            foreach (var (t, agl) in enemies)
            {
                float? h = GroundHeight(terrains, t.position);
                if (h == null) { outside++; continue; }
                Undo.RecordObject(t, "Use Canyon Map");
                var pos = t.position;
                pos.y = h.Value + agl;
                t.position = pos;
                if (t.GetComponentInChildren<Combat.SamSite>(true) != null)   // ground sites stay level
                    t.rotation = Quaternion.Euler(0f, t.eulerAngles.y, 0f);
            }

            Selection.activeGameObject = root;
            EditorSceneManager.MarkSceneDirty(root.scene);
            Debug.Log($"[DeltaAux] Canyon Map {size.x * 2:0} × {size.z * 2:0} m — {Clearance:0} m below the ship. {enemies.Count - outside} enemies fitted to the ground" +
                      (outside > 0 ? $", {outside} outside the map (left as-is)" : "") + ". Save the scene (Ctrl+S).");
        }

        [MenuItem("DeltaAux/Map/Canyon Performance/Low")] static void PerfLow() => SetPerf(TerrainPerformance.Preset.Low);
        [MenuItem("DeltaAux/Map/Canyon Performance/Medium")] static void PerfMed() => SetPerf(TerrainPerformance.Preset.Medium);
        [MenuItem("DeltaAux/Map/Canyon Performance/High")] static void PerfHigh() => SetPerf(TerrainPerformance.Preset.High);

        /// <summary>Only the load preset, without rebuilding the map (works during play too — but changes made during play aren't saved).</summary>
        static void SetPerf(TerrainPerformance.Preset p)
        {
            var root = FindInactive(Root);
            if (root == null) { EditorUtility.DisplayDialog("Canyon Map", "No Canyon Map in the scene. Run DeltaAux > Map > Use Canyon Map first.", "OK"); return; }
            var perf = root.GetComponent<TerrainPerformance>();
            if (perf == null) perf = Undo.AddComponent<TerrainPerformance>(root);
            Undo.RecordObject(perf, "Canyon Performance");
            perf.SetPreset(p);
            foreach (var t in root.GetComponentsInChildren<Terrain>(true)) EditorUtility.SetDirty(t);
            if (!EditorApplication.isPlaying) EditorSceneManager.MarkSceneDirty(root.scene);
            Debug.Log($"[DeltaAux] Canyon Map performance preset: {p}");
        }

        // ─────────────────────────────────────────────
        //  Join two maps: attach the canyon to one edge of the heightmap map
        // ─────────────────────────────────────────────

        const float SeamBand = 1500f;   // width over which the heightmap map is gradually fitted to the canyon border height (m)

        [MenuItem("DeltaAux/Map/Join Canyon + Heightmap Map/Canyon East (+X)")] static void JoinE() => Join(new Vector2Int(1, 0));
        [MenuItem("DeltaAux/Map/Join Canyon + Heightmap Map/Canyon West (-X)")] static void JoinW() => Join(new Vector2Int(-1, 0));
        [MenuItem("DeltaAux/Map/Join Canyon + Heightmap Map/Canyon North (+Z)")] static void JoinN() => Join(new Vector2Int(0, 1));
        [MenuItem("DeltaAux/Map/Join Canyon + Heightmap Map/Canyon South (-Z)")] static void JoinS() => Join(new Vector2Int(0, -1));

        /// <summary>
        /// Attaches the canyon (8 km) outside one edge of the heightmap map (Map Terrain) and enables both.
        ///   · height: raises or lowers the canyon so the average heights along the shared edge match
        ///   · seam: smoothly fits a SeamBand-wide strip on the heightmap side to the canyon border height
        ///     (the original heightmap TerrainData is untouched — a copy *_joined.asset is modified; rerunning starts fresh from the original)
        ///   · enemies (Placed Enemies) are moved onto the new ground
        /// </summary>
        static void Join(Vector2Int dir)
        {
            if (EditorApplication.isPlaying) { EditorUtility.DisplayDialog("Join Maps", "Stop play mode before running this.", "OK"); return; }
            var canyon = FindInactive(Root);
            var old = FindInactive(OldTerrain);
            if (canyon == null || old == null)
            {
                EditorUtility.DisplayDialog("Join Maps", "The scene needs both 'Canyon Map' and 'Map Terrain'.", "OK");
                return;
            }
            var oldT = old.GetComponent<Terrain>();
            var cts = canyon.GetComponentsInChildren<Terrain>(true);
            if (oldT == null || oldT.terrainData == null || cts.Length == 0) return;

            // enemies: remember height over the current ground
            var enemies = RememberEnemies();

            Undo.RecordObject(old, "Join Maps");
            old.SetActive(true);
            Undo.RecordObject(canyon, "Join Maps");
            canyon.SetActive(true);

            // heightmap map: fresh copy from the original
            var data = FreshJoinedCopy(old, oldT, out string joined);
            if (data == null) return;

            Vector3 o = oldT.GetPosition(), S = data.size;
            Vector3 tile = cts[0].terrainData.size;
            Vector2 C = new Vector2(tile.x * 2f, tile.z * 2f);

            // canyon position (horizontal): outside the map edge, centered on the edge
            Undo.RecordObject(canyon.transform, "Join Maps");
            Vector3 rp = canyon.transform.position;
            if (dir.x != 0)
            {
                rp.x = dir.x > 0 ? o.x + S.x : o.x - C.x;
                rp.z = o.z + (S.z - C.y) * 0.5f;
            }
            else
            {
                rp.z = dir.y > 0 ? o.z + S.z : o.z - C.y;
                rp.x = o.x + (S.x - C.x) * 0.5f;
            }
            rp.y = 0f;
            canyon.transform.position = rp;

            // shared edge (world): coordinate on the edge = edge, range along the edge axis = overlap of canyon width and map width
            bool alongZ = dir.x != 0;
            float edge = dir.x > 0 ? o.x + S.x : dir.x < 0 ? o.x : dir.y > 0 ? o.z + S.z : o.z;
            float a0 = alongZ ? Mathf.Max(o.z, rp.z) : Mathf.Max(o.x, rp.x);
            float a1 = alongZ ? Mathf.Min(o.z + S.z, rp.z + C.y) : Mathf.Min(o.x + S.x, rp.x + C.x);
            Vector3 P(float along, float e) => alongZ ? new Vector3(e, 0f, along) : new Vector3(along, 0f, e);
            float inset = 0.5f;   // sample slightly inside the edge (avoids out-of-bounds checks)
            float canyonSide = edge + (dir.x + dir.y) * inset, oldSide = edge - (dir.x + dir.y) * inset;

            // height fitting: average height difference along the edge
            double sumOld = 0, sumCan = 0;
            int n = 0;
            for (int i = 0; i <= 200; i++)
            {
                float a = Mathf.Lerp(a0, a1, i / 200f);
                float? hc = GroundHeight(cts, P(a, canyonSide));
                if (hc == null) continue;
                sumOld += o.y + oldT.SampleHeight(P(a, oldSide));
                sumCan += hc.Value;
                n++;
            }
            if (n > 0) rp.y = (float)((sumOld - sumCan) / n);
            canyon.transform.position = rp;

            string seamInfo = FitSeam(old, oldT, data, canyon, cts, dir, joined);
            ResnapEnemies(enemies);
            PutMapOnWorldLayer(false);

            EditorSceneManager.MarkSceneDirty(old.scene);
            Selection.activeGameObject = canyon;
            float W = alongZ ? S.x + C.x : Mathf.Max(S.x, C.x), D = alongZ ? Mathf.Max(S.z, C.y) : S.z + C.y;
            Debug.Log($"[DeltaAux] Maps joined — about {W / 1000f:0.0} × {D / 1000f:0.0} km total, canyon height set to {rp.y:0} m" +
                      seamInfo + ". Save the scene (Ctrl+S). Set the start position with DeltaAux > Move Player Spawn Here.");
        }

        [MenuItem("DeltaAux/Map/Put Map On World Layer")]
        static void PutMapOnWorldLayerMenu() => PutMapOnWorldLayer(true);

        /// <summary>
        /// Puts terrain · water on the World layer (collision avoidance · Vulcan rounds · aiming line of sight only see World). Also fixed automatically at play start, but
        /// saving it in the scene gives the same state in the editor.
        /// </summary>
        internal static void PutMapOnWorldLayer(bool log)
        {
            if (LayerMask.NameToLayer(WorldLayer.Name) < 0)
            {
                Debug.LogWarning("[DeltaAux] No World layer — create the layers with DeltaAux > Build Flight Test Scene.");
                return;
            }
            var list = WorldLayer.MapObjectsToFix();
            if (list.Count > 0)
            {
                Undo.RecordObjects(list.ToArray(), "Map World Layer");
                WorldLayer.ApplyToMap();
                foreach (var go in list) EditorUtility.SetDirty(go);
                EditorSceneManager.MarkSceneDirty(list[0].scene);
            }
            if (log) Debug.Log($"[DeltaAux] Moved {list.Count} terrain · water objects to the World layer" + (list.Count > 0 ? ". Save the scene (Ctrl+S)." : " (all already World)."));
        }

        /// <summary>
        /// Refits only the seam with the current layout — for when the canyon or heightmap map was raised or lowered by hand and a gap · step appeared.
        /// The maps don't move; the SeamBand-wide strip on the heightmap side is re-joined to the canyon border height (texture blending redone too).
        /// The attached side is detected automatically from the two map positions.
        /// </summary>
        [MenuItem("DeltaAux/Map/Join Canyon + Heightmap Map/Refit Seam (keep current positions)", false, 100)]
        static void RefitSeam()
        {
            if (EditorApplication.isPlaying) { EditorUtility.DisplayDialog("Refit Seam", "Stop play mode before running this.", "OK"); return; }
            var canyon = FindInactive(Root);
            var old = FindInactive(OldTerrain);
            if (canyon == null || old == null)
            {
                EditorUtility.DisplayDialog("Refit Seam", "The scene needs both 'Canyon Map' and 'Map Terrain'.", "OK");
                return;
            }
            var oldT = old.GetComponent<Terrain>();
            var cts = canyon.GetComponentsInChildren<Terrain>(true);
            if (oldT == null || oldT.terrainData == null || cts.Length == 0) return;

            var enemies = RememberEnemies();
            var data = FreshJoinedCopy(old, oldT, out string joined);
            if (data == null) return;

            // attached side: which edge of the heightmap map the canyon is outside of
            Vector3 o = oldT.GetPosition(), S = data.size;
            var cb = TerrainBounds(cts);
            float ox = (cb.center.x - (o.x + S.x * 0.5f)) / ((S.x + cb.size.x) * 0.5f);
            float oz = (cb.center.z - (o.z + S.z * 0.5f)) / ((S.z + cb.size.z) * 0.5f);
            var dir = Mathf.Abs(ox) >= Mathf.Abs(oz) ? new Vector2Int(ox > 0 ? 1 : -1, 0) : new Vector2Int(0, oz > 0 ? 1 : -1);

            string seamInfo = FitSeam(old, oldT, data, canyon, cts, dir, joined);
            ResnapEnemies(enemies);
            PutMapOnWorldLayer(false);
            EditorSceneManager.MarkSceneDirty(old.scene);
            string side = dir.x > 0 ? "east (+X)" : dir.x < 0 ? "west (-X)" : dir.y > 0 ? "north (+Z)" : "south (-Z)";
            Debug.Log($"[DeltaAux] Seam refitted — canyon on the {side} side, canyon height {canyon.transform.position.y:0} m unchanged" +
                      seamInfo + ". Save the scene (Ctrl+S).");
        }

        static List<(Transform t, float agl)> RememberEnemies()
        {
            var enemies = new List<(Transform t, float agl)>();
            var placed = GameObject.Find("Placed Enemies");
            if (placed != null)
                foreach (Transform c in placed.transform)
                {
                    bool sam = c.GetComponentInChildren<Combat.SamSite>(true) != null;
                    enemies.Add((c, sam ? 0f : Mathf.Max(GroundProbe.AltitudeAgl(c.position) ?? 40f, 0f)));
                }
            return enemies;
        }

        static void ResnapEnemies(List<(Transform t, float agl)> enemies)
        {
            foreach (var (t, agl) in enemies)
            {
                float? g = GroundProbe.AltitudeAgl(t.position);
                if (g == null) continue;
                Undo.RecordObject(t, "Join Maps");
                t.position += Vector3.up * (agl - g.Value);
            }
        }

        static Bounds TerrainBounds(Terrain[] ts)
        {
            var b = new Bounds(ts[0].GetPosition(), Vector3.zero);
            foreach (var t in ts)
            {
                b.Encapsulate(t.GetPosition());
                b.Encapsulate(t.GetPosition() + t.terrainData.size);
            }
            return b;
        }

        /// <summary>
        /// Uses a fresh copy (*_joined.asset) of the heightmap map TerrainData from the original.
        /// If a previous fit moved the map down to widen the height range, restores the position so ground outside the fit sits at the same world height.
        /// </summary>
        static TerrainData FreshJoinedCopy(GameObject old, Terrain oldT, out string joined)
        {
            var curData = oldT.terrainData;
            string cur = AssetDatabase.GetAssetPath(curData);
            string orig = cur.EndsWith("_joined.asset") ? cur.Replace("_joined.asset", ".asset") : cur;
            joined = orig.Replace(".asset", "_joined.asset");
            var origData = AssetDatabase.LoadAssetAtPath<TerrainData>(orig);
            if (origData == null) { Debug.LogError($"[DeltaAux] Original terrain {orig} not found"); return null; }

            float newY = oldT.GetPosition().y;
            if (cur != orig && curData != null)
            {
                // per grid point (current world height − original height) → median = height to place the original at (seam band points are few, so ignored)
                var diffs = new List<float>();
                Vector3 p0 = oldT.GetPosition();
                for (int i = 0; i <= 32; i++)
                    for (int j = 0; j <= 32; j++)
                    {
                        float u = i / 32f, v = j / 32f;
                        float world = p0.y + curData.GetInterpolatedHeight(u, v);
                        diffs.Add(world - origData.GetInterpolatedHeight(u, v));
                    }
                diffs.Sort();
                newY = diffs[diffs.Count / 2];
            }

            AssetDatabase.DeleteAsset(joined);
            AssetDatabase.CopyAsset(orig, joined);
            var data = AssetDatabase.LoadAssetAtPath<TerrainData>(joined);
            Undo.RecordObject(oldT, "Join Maps");
            oldT.terrainData = data;
            var col = old.GetComponent<TerrainCollider>();
            if (col != null) { Undo.RecordObject(col, "Join Maps"); col.terrainData = data; }
            if (Mathf.Abs(newY - old.transform.position.y) > 0.01f)
            {
                Undo.RecordObject(old.transform, "Join Maps");
                old.transform.position += Vector3.up * (newY - oldT.GetPosition().y);
            }
            return data;
        }

        /// <summary>
        /// Seam fitting (map positions unchanged): gradually fits the heightmap map's SeamBand width to the canyon border height + texture blending.
        /// If the canyon border is outside the heightmap height range, the range is widened (map heights unchanged) to join without a step.
        /// </summary>
        static string FitSeam(GameObject old, Terrain oldT, TerrainData data, GameObject canyon, Terrain[] cts, Vector2Int dir, string joined)
        {
            Vector3 o = oldT.GetPosition(), S = data.size;
            var cb = TerrainBounds(cts);
            bool alongZ = dir.x != 0;
            int sgn = dir.x + dir.y;
            float edge = dir.x > 0 ? o.x + S.x : dir.x < 0 ? o.x : dir.y > 0 ? o.z + S.z : o.z;
            float cEdge = dir.x > 0 ? cb.min.x : dir.x < 0 ? cb.max.x : dir.y > 0 ? cb.min.z : cb.max.z;
            float a0 = alongZ ? Mathf.Max(o.z, cb.min.z) : Mathf.Max(o.x, cb.min.x);
            float a1 = alongZ ? Mathf.Min(o.z + S.z, cb.max.z) : Mathf.Min(o.x + S.x, cb.max.x);
            if (a1 - a0 < 10f) return " — no shared edge, seam not fitted";
            float inset = 0.5f;
            float canyonSide = cEdge + sgn * inset;   // just inside the canyon border (the canyon's real border even if hand-moved with a gap · overlap)
            Vector3 P(float along, float e) => alongZ ? new Vector3(e, 0f, along) : new Vector3(along, 0f, e);

            // canyon border height range → widen if outside the heightmap height range
            float tMin = float.MaxValue, tMax = float.MinValue;
            for (int i = 0; i <= 400; i++)
            {
                float? hc = GroundHeight(cts, P(Mathf.Lerp(a0 + inset, a1 - inset, i / 400f), canyonSide));
                if (hc == null) continue;
                tMin = Mathf.Min(tMin, hc.Value);
                tMax = Mathf.Max(tMax, hc.Value);
            }
            if (tMin > tMax) return " — couldn't read the canyon border height, seam not fitted";

            int r = data.heightmapResolution;
            var h = data.GetHeights(0, 0, r, r);
            string rangeInfo = "";
            if (tMin < o.y || tMax > o.y + S.y)
            {
                float lo = Mathf.Min(o.y, tMin - 5f), hi = Mathf.Max(o.y + S.y, tMax + 5f);
                for (int zi = 0; zi < r; zi++)
                    for (int xi = 0; xi < r; xi++)
                        h[zi, xi] = (o.y + h[zi, xi] * S.y - lo) / (hi - lo);
                data.size = new Vector3(S.x, hi - lo, S.z);
                if (!Mathf.Approximately(lo, o.y))
                {
                    Undo.RecordObject(old.transform, "Join Maps");
                    old.transform.position += Vector3.up * (lo - o.y);
                }
                o = oldT.GetPosition();
                S = data.size;
                rangeInfo = $", heightmap height range widened to {S.y:0} m";
            }

            for (int zi = 0; zi < r; zi++)
                for (int xi = 0; xi < r; xi++)
                {
                    float wx = o.x + xi / (float)(r - 1) * S.x, wz = o.z + zi / (float)(r - 1) * S.z;
                    float along = alongZ ? wz : wx, across = alongZ ? wx : wz;
                    float d = Mathf.Abs(edge - across);
                    if (d >= SeamBand) continue;
                    // weaker beyond the canyon width along the edge (fades out at the ends)
                    float outside = along < a0 ? a0 - along : along > a1 ? along - a1 : 0f;
                    if (outside >= SeamBand) continue;
                    float? target = GroundHeight(cts, P(Mathf.Clamp(along, a0 + inset, a1 - inset), canyonSide));
                    if (target == null) continue;
                    float w = Smooth(1f - d / SeamBand) * Smooth(1f - outside / SeamBand);
                    h[zi, xi] = Mathf.Lerp(h[zi, xi], Mathf.Clamp01((target.Value - o.y) / S.y), w);
                }
            data.SetHeights(0, 0, h);
            FixFarMap(canyon);
            string texInfo = BlendSeamTextures(oldT, data, cts, alongZ, edge, a0, a1, canyonSide, inset, joined);
            EditorUtility.SetDirty(data);
            AssetDatabase.SaveAssets();
            float gap = Mathf.Abs(cEdge - edge);
            return rangeInfo + texInfo + (gap > 1f ? $" (horizontal gap of {gap:0} m between the maps — this won't fill a horizontal gap, move the map against the edge)" : "");
        }

        const string CanyonMatPath = "Assets/DeltaAux/Terrain/CanyonTerrain.mat";

        /// <summary>
        /// The canyon shader paints beyond 1 km with the whole-map color map (_FarTex etc.) — its reference (_FarMapMin/Size) is the demo position, so
        /// moving the canyon misaligns the colors. The current position is written into a material copy (Assets/DeltaAux/Terrain/CanyonTerrain.mat).
        /// </summary>
        internal static void FixFarMap(GameObject canyon)
        {
            var src = AssetDatabase.LoadAssetAtPath<Material>(MaterialPath);
            if (src == null) return;
            var mat = AssetDatabase.LoadAssetAtPath<Material>(CanyonMatPath);
            if (mat == null)
            {
                mat = new Material(src) { name = "CanyonTerrain" };
                AssetDatabase.CreateAsset(mat, CanyonMatPath);
            }
            var ts = canyon.GetComponentsInChildren<Terrain>(true);
            if (ts.Length == 0) return;
            float minX = float.MaxValue, minZ = float.MaxValue, maxX = float.MinValue, maxZ = float.MinValue;
            foreach (var t in ts)
            {
                Vector3 o = t.GetPosition(), sz = t.terrainData.size;
                minX = Mathf.Min(minX, o.x); minZ = Mathf.Min(minZ, o.z);
                maxX = Mathf.Max(maxX, o.x + sz.x); maxZ = Mathf.Max(maxZ, o.z + sz.z);
            }
            var min = new Vector4(minX, minZ, 0f, 0f);
            var size = new Vector4(maxX - minX, maxZ - minZ, 0f, 0f);
            foreach (var n in new[] { "", "1", "2", "3" })
            {
                if (mat.HasProperty("_FarMapMin" + n)) mat.SetVector("_FarMapMin" + n, min);
                if (mat.HasProperty("_FarMapSize" + n)) mat.SetVector("_FarMapSize" + n, size);
            }
            EditorUtility.SetDirty(mat);
            foreach (var t in ts)
            {
                Undo.RecordObject(t, "Canyon Far Map");
                t.materialTemplate = mat;
            }
        }

        /// <summary>
        /// Seam color blending (heightmap map side):
        ///   · matches the satellite color layer's brightness · hue to the canyon average color (diffuse remap of a layer copy)
        ///   · adds the 3 canyon layers most used along the border (4 total = 1 pass, same GPU cost)
        ///   · over the SeamBand width, fades from the satellite layer to the canyon border layer mix
        /// </summary>
        static string BlendSeamTextures(Terrain oldT, TerrainData data, Terrain[] cts, bool alongZ, float edge,
                                        float a0, float a1, float canyonSide, float inset, string joinedPath)
        {
            var canLayers = cts[0].terrainData.terrainLayers;
            if (canLayers == null || canLayers.Length == 0 || data.terrainLayers.Length == 0) return "";
            Vector3 P(float along, float e) => alongZ ? new Vector3(e, 0f, along) : new Vector3(along, 0f, e);

            // 1) layer mix along the canyon border (512 points)
            const int N = 512;
            var edgeSplat = new float[N, canLayers.Length];
            var total = new float[canLayers.Length];
            for (int i = 0; i < N; i++)
            {
                float a = Mathf.Lerp(a0 + inset, a1 - inset, i / (N - 1f));
                Vector3 w = P(a, canyonSide);
                foreach (var t in cts)
                {
                    Vector3 o = t.GetPosition(), sz = t.terrainData.size;
                    if (w.x < o.x || w.z < o.z || w.x > o.x + sz.x || w.z > o.z + sz.z) continue;
                    var td = t.terrainData;
                    int ar = td.alphamapResolution;
                    int ax = Mathf.Clamp(Mathf.RoundToInt((w.x - o.x) / sz.x * (ar - 1)), 0, ar - 1);
                    int az = Mathf.Clamp(Mathf.RoundToInt((w.z - o.z) / sz.z * (ar - 1)), 0, ar - 1);
                    var am = td.GetAlphamaps(ax, az, 1, 1);
                    for (int l = 0; l < Mathf.Min(canLayers.Length, am.GetLength(2)); l++)
                    {
                        edgeSplat[i, l] = am[0, 0, l];
                        total[l] += am[0, 0, l];
                    }
                    break;
                }
            }
            var top = Enumerable.Range(0, canLayers.Length).OrderByDescending(l => total[l]).Take(3).Where(l => total[l] > 0f).ToArray();
            if (top.Length == 0) return "";

            // 2) satellite layer copy: matched to the canyon average color (original layer untouched)
            var sat = data.terrainLayers[0];   // Join copies fresh from the original, so this is always the original satellite layer
            string layerPath = joinedPath.Replace(".asset", "_SatLayer.terrainlayer");
            var satCopy = Object.Instantiate(sat);
            satCopy.name = "SatLayer_joined";
            AssetDatabase.DeleteAsset(layerPath);
            AssetDatabase.CreateAsset(satCopy, layerPath);
            Color canAvg = Color.black;
            float wsum = 0f;
            foreach (int l in top)
            {
                Vector4 rm = canLayers[l].diffuseRemapMax;
                Color c = AverageColor(canLayers[l].diffuseTexture);
                c = new Color(c.r * rm.x, c.g * rm.y, c.b * rm.z);
                canAvg += c * total[l];
                wsum += total[l];
            }
            canAvg /= Mathf.Max(wsum, 1e-4f);
            Color satAvg = AverageColor(sat.diffuseTexture);
            string colorInfo = "";
            if (satAvg.maxColorComponent > 0.01f && canAvg.maxColorComponent > 0.01f)
            {
                // match brightness fully and hue only halfway (keeps some of the satellite photo look)
                float lumRatio = Lum(canAvg) / Mathf.Max(Lum(satAvg), 1e-3f);
                Vector3 ch = new Vector3(canAvg.r / Mathf.Max(satAvg.r, 1e-3f), canAvg.g / Mathf.Max(satAvg.g, 1e-3f), canAvg.b / Mathf.Max(satAvg.b, 1e-3f));
                Vector3 remap = Vector3.Lerp(Vector3.one * lumRatio, ch, 0.5f);
                remap = new Vector3(Mathf.Clamp(remap.x, 0.4f, 3f), Mathf.Clamp(remap.y, 0.4f, 3f), Mathf.Clamp(remap.z, 0.4f, 3f));
                satCopy.diffuseRemapMax = new Vector4(remap.x, remap.y, remap.z, 1f);
                colorInfo = $", satellite color correction ×({remap.x:0.00}, {remap.y:0.00}, {remap.z:0.00})";
            }
            EditorUtility.SetDirty(satCopy);

            // 3) layers: satellite + 3 canyon (4 total = 1 pass), alphamap resolution 1024 or more (smoother seam)
            var layers = new List<TerrainLayer> { satCopy };
            foreach (int l in top) layers.Add(canLayers[l]);
            data.alphamapResolution = Mathf.Max(data.alphamapResolution, 1024);
            data.terrainLayers = layers.ToArray();
            int r = data.alphamapResolution;
            Vector3 O = oldT.GetPosition(), S = data.size;
            var map = new float[r, r, layers.Count];
            for (int zi = 0; zi < r; zi++)
                for (int xi = 0; xi < r; xi++)
                {
                    float wx = O.x + xi / (float)(r - 1) * S.x, wz = O.z + zi / (float)(r - 1) * S.z;
                    float along = alongZ ? wz : wx, across = alongZ ? wx : wz;
                    float d = Mathf.Abs(edge - across);
                    float outside = along < a0 ? a0 - along : along > a1 ? along - a1 : 0f;
                    float wgt = d >= SeamBand || outside >= SeamBand ? 0f : Smooth(1f - d / SeamBand) * Smooth(1f - outside / SeamBand);
                    map[zi, xi, 0] = 1f - wgt;
                    if (wgt <= 0f) continue;
                    int i = Mathf.Clamp(Mathf.RoundToInt((Mathf.Clamp(along, a0, a1) - a0) / Mathf.Max(a1 - a0, 1f) * (N - 1)), 0, N - 1);
                    float sum = 0f;
                    for (int k = 0; k < top.Length; k++) sum += edgeSplat[i, top[k]];
                    for (int k = 0; k < top.Length; k++)
                        map[zi, xi, k + 1] = wgt * (sum > 1e-4f ? edgeSplat[i, top[k]] / sum : 1f / top.Length);
                }
            data.SetAlphamaps(0, 0, map);
            return $", seam texture blending (canyon layers {string.Join("·", top.Select(l => canLayers[l].name))}){colorInfo}";
        }

        static float Lum(Color c) => 0.2126f * c.r + 0.7152f * c.g + 0.0722f * c.b;

        /// <summary>Average texture color (even unreadable textures — downscaled to 64×64 on the GPU and read).</summary>
        static Color AverageColor(Texture tex)
        {
            if (tex == null) return Color.gray;
            var rt = RenderTexture.GetTemporary(64, 64, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            Graphics.Blit(tex, rt);
            var prev = RenderTexture.active;
            RenderTexture.active = rt;
            var t2 = new Texture2D(64, 64, TextureFormat.RGBA32, false, false);
            t2.ReadPixels(new Rect(0, 0, 64, 64), 0, 0);
            t2.Apply();
            RenderTexture.active = prev;
            RenderTexture.ReleaseTemporary(rt);
            Color sum = Color.black;
            foreach (var c in t2.GetPixels()) sum += c;
            Object.DestroyImmediate(t2);
            return sum / (64 * 64);
        }

        static float Smooth(float x)
        {
            x = Mathf.Clamp01(x);
            return x * x * (3f - 2f * x);
        }

        [MenuItem("DeltaAux/Map/Use Heightmap Map (previous)")]
        static void UsePrevious()
        {
            if (EditorApplication.isPlaying) return;
            var oldMap = FindInactive(OldTerrain);
            if (oldMap == null) { EditorUtility.DisplayDialog("Map", $"No '{OldTerrain}' in the scene.", "OK"); return; }
            Undo.RecordObject(oldMap, "Use Heightmap Map");
            oldMap.SetActive(true);
            var canyon = GameObject.Find(Root);
            if (canyon != null)
            {
                Undo.RecordObject(canyon, "Use Heightmap Map");
                canyon.SetActive(false);
            }
            EditorSceneManager.MarkSceneDirty(oldMap.scene);
        }

        static float? GroundHeight(System.Collections.IEnumerable terrains, Vector3 world)
        {
            foreach (Terrain t in terrains)
            {
                Vector3 o = t.GetPosition(), s = t.terrainData.size;
                if (world.x < o.x || world.z < o.z || world.x > o.x + s.x || world.z > o.z + s.z) continue;
                return o.y + t.SampleHeight(world);
            }
            return null;
        }

        internal static GameObject FindInactive(string name)
        {
            foreach (var go in EditorSceneManager.GetActiveScene().GetRootGameObjects())
                if (go.name == name) return go;
            return null;
        }
    }
}
