using System.Collections.Generic;
using System.Linq;
using DeltaAux.Flight;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace DeltaAux.EditorTools
{
    /// <summary>
    /// 맵 교체: CanyonEnvironment 에셋의 지형 4장(2×2, 약 8 × 8 km)을 지금 씬(FlightTest)에 넣음.
    ///   · 데모 씬을 열지 않고 TerrainData 에셋으로 직접 만듦 (데모의 나무 컬링 스크립트가 지형 데이터를 런타임 복사본으로 바꾸는 걸 피함)
    ///   · 지도 가운데를 PlayerShip 아래에, 가운데 지면이 기체보다 Clearance만큼 아래
    ///   · 이전 "Map Terrain"(하이트맵 지형)은 지우지 않고 비활성 — 되돌리기 메뉴로 다시 켬
    ///   · "Placed Enemies" 아래 적은 새 지면 위로 (이전 지면 대비 높이 유지, SAM 포대는 지면에 바로)
    /// 비행용으로 나무 · 풀 거리와 지형 LOD를 조정 (데모 값은 지상 1인칭 기준).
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
            if (EditorApplication.isPlaying) { EditorUtility.DisplayDialog("Canyon Map", "플레이를 멈춘 뒤 실행하세요.", "확인"); return; }

            var tiles = new TerrainData[2, 2];
            for (int x = 0; x < 2; x++)
                for (int z = 0; z < 2; z++)
                {
                    tiles[x, z] = AssetDatabase.LoadAssetAtPath<TerrainData>($"{TerrainDir}/WC_Terrain_{x}_{z}.asset");
                    if (tiles[x, z] == null)
                    {
                        EditorUtility.DisplayDialog("Canyon Map", $"{TerrainDir}/WC_Terrain_{x}_{z}.asset이 없습니다. CanyonEnvironment 에셋을 임포트하세요.", "확인");
                        return;
                    }
                }
            var mat = AssetDatabase.LoadAssetAtPath<Material>(MaterialPath);

            // 적의 이전 지면 대비 높이 (옛 지형이 켜져 있을 때 측정)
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

            // 렌더 부하: 나무 · 풀 · LOD는 TerrainPerformance (기본 Medium, 플레이 중 Inspector에서 바꿔 봄)
            root.AddComponent<TerrainPerformance>().Apply();

            // 지도 가운데를 기체 아래에 (가운데 = 네 장이 만나는 모서리)
            var ship = GameObject.Find("PlayerShip");
            Vector3 p = ship != null ? ship.transform.position : Vector3.zero;
            float center = tiles[1, 1].GetInterpolatedHeight(0f, 0f);
            root.transform.position = new Vector3(p.x - size.x, p.y - Clearance - center, p.z - size.z);
            FixFarMap(root);
            WaterMenu.AddCanyonWater(root);   // 데모와 같은 수위의 물
            PutMapOnWorldLayer(false);        // 충돌 회피 · 탄 · 시야가 지형을 보게

            // 적을 새 지면 위로
            int outside = 0;
            foreach (var (t, agl) in enemies)
            {
                float? h = GroundHeight(terrains, t.position);
                if (h == null) { outside++; continue; }
                Undo.RecordObject(t, "Use Canyon Map");
                var pos = t.position;
                pos.y = h.Value + agl;
                t.position = pos;
                if (t.GetComponentInChildren<Combat.SamSite>(true) != null)   // 지상 포대는 수평으로
                    t.rotation = Quaternion.Euler(0f, t.eulerAngles.y, 0f);
            }

            Selection.activeGameObject = root;
            EditorSceneManager.MarkSceneDirty(root.scene);
            Debug.Log($"[DeltaAux] Canyon Map {size.x * 2:0} × {size.z * 2:0} m — 기체 아래 {Clearance:0} m. 적 {enemies.Count - outside}개 지면 맞춤" +
                      (outside > 0 ? $", {outside}개는 지도 밖 (그대로 둠)" : "") + ". 씬을 저장하세요 (Ctrl+S).");
        }

        [MenuItem("DeltaAux/Map/Canyon Performance/Low")] static void PerfLow() => SetPerf(TerrainPerformance.Preset.Low);
        [MenuItem("DeltaAux/Map/Canyon Performance/Medium")] static void PerfMed() => SetPerf(TerrainPerformance.Preset.Medium);
        [MenuItem("DeltaAux/Map/Canyon Performance/High")] static void PerfHigh() => SetPerf(TerrainPerformance.Preset.High);

        /// <summary>지도를 다시 만들지 않고 부하 프리셋만 (플레이 중에도 됨 — 단 플레이 중 변경은 저장 안 됨).</summary>
        static void SetPerf(TerrainPerformance.Preset p)
        {
            var root = FindInactive(Root);
            if (root == null) { EditorUtility.DisplayDialog("Canyon Map", "씬에 Canyon Map이 없습니다. DeltaAux > Map > Use Canyon Map을 먼저 실행하세요.", "확인"); return; }
            var perf = root.GetComponent<TerrainPerformance>();
            if (perf == null) perf = Undo.AddComponent<TerrainPerformance>(root);
            Undo.RecordObject(perf, "Canyon Performance");
            perf.SetPreset(p);
            foreach (var t in root.GetComponentsInChildren<Terrain>(true)) EditorUtility.SetDirty(t);
            if (!EditorApplication.isPlaying) EditorSceneManager.MarkSceneDirty(root.scene);
            Debug.Log($"[DeltaAux] Canyon Map 성능 프리셋: {p}");
        }

        // ─────────────────────────────────────────────
        //  두 맵 합치기: 캐니언을 하이트맵 지도 한쪽 변에 붙임
        // ─────────────────────────────────────────────

        const float SeamBand = 1500f;   // 하이트맵 지도를 캐니언 경계 높이로 서서히 맞추는 폭 (m)

        [MenuItem("DeltaAux/Map/Join Canyon + Heightmap Map/Canyon East (+X)")] static void JoinE() => Join(new Vector2Int(1, 0));
        [MenuItem("DeltaAux/Map/Join Canyon + Heightmap Map/Canyon West (-X)")] static void JoinW() => Join(new Vector2Int(-1, 0));
        [MenuItem("DeltaAux/Map/Join Canyon + Heightmap Map/Canyon North (+Z)")] static void JoinN() => Join(new Vector2Int(0, 1));
        [MenuItem("DeltaAux/Map/Join Canyon + Heightmap Map/Canyon South (-Z)")] static void JoinS() => Join(new Vector2Int(0, -1));

        /// <summary>
        /// 캐니언(8 km)을 하이트맵 지도(Map Terrain) 한 변 바깥에 붙여 둘 다 켬.
        ///   · 높이: 맞닿는 변의 평균 높이가 같도록 캐니언을 올리거나 내림
        ///   · 이음매: 하이트맵 지도 쪽 SeamBand 폭을 캐니언 경계 높이로 부드럽게 맞춤
        ///     (하이트맵 원본 TerrainData는 그대로 — 복사본 *_joined.asset을 고쳐서 씀, 다시 실행하면 원본에서 새로)
        ///   · 적(Placed Enemies)은 새 지면 위로
        /// </summary>
        static void Join(Vector2Int dir)
        {
            if (EditorApplication.isPlaying) { EditorUtility.DisplayDialog("Join Maps", "플레이를 멈춘 뒤 실행하세요.", "확인"); return; }
            var canyon = FindInactive(Root);
            var old = FindInactive(OldTerrain);
            if (canyon == null || old == null)
            {
                EditorUtility.DisplayDialog("Join Maps", "씬에 'Canyon Map'과 'Map Terrain'이 둘 다 있어야 합니다.", "확인");
                return;
            }
            var oldT = old.GetComponent<Terrain>();
            var cts = canyon.GetComponentsInChildren<Terrain>(true);
            if (oldT == null || oldT.terrainData == null || cts.Length == 0) return;

            // 적: 지금 지면 대비 높이 기억
            var enemies = RememberEnemies();

            Undo.RecordObject(old, "Join Maps");
            old.SetActive(true);
            Undo.RecordObject(canyon, "Join Maps");
            canyon.SetActive(true);

            // 하이트맵 지도: 원본에서 새 복사본
            var data = FreshJoinedCopy(old, oldT, out string joined);
            if (data == null) return;

            Vector3 o = oldT.GetPosition(), S = data.size;
            Vector3 tile = cts[0].terrainData.size;
            Vector2 C = new Vector2(tile.x * 2f, tile.z * 2f);

            // 캐니언 위치 (수평): 지도 변 바깥, 변 가운데에 맞춤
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

            // 맞닿는 변 (월드): 변 위 좌표 = edge, 변 방향 축 범위 = 캐니언 폭과 지도 폭의 겹침
            bool alongZ = dir.x != 0;
            float edge = dir.x > 0 ? o.x + S.x : dir.x < 0 ? o.x : dir.y > 0 ? o.z + S.z : o.z;
            float a0 = alongZ ? Mathf.Max(o.z, rp.z) : Mathf.Max(o.x, rp.x);
            float a1 = alongZ ? Mathf.Min(o.z + S.z, rp.z + C.y) : Mathf.Min(o.x + S.x, rp.x + C.x);
            Vector3 P(float along, float e) => alongZ ? new Vector3(e, 0f, along) : new Vector3(along, 0f, e);
            float inset = 0.5f;   // 변에서 살짝 안쪽을 샘플 (경계 밖 판정 방지)
            float canyonSide = edge + (dir.x + dir.y) * inset, oldSide = edge - (dir.x + dir.y) * inset;

            // 높이 맞춤: 변을 따라 평균 높이 차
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
            Debug.Log($"[DeltaAux] 두 맵 합침 — 전체 약 {W / 1000f:0.0} × {D / 1000f:0.0} km, 캐니언 높이 {rp.y:0} m로 맞춤" +
                      seamInfo + ". 씬을 저장하세요 (Ctrl+S). 시작 위치는 DeltaAux > Move Player Spawn Here.");
        }

        [MenuItem("DeltaAux/Map/Put Map On World Layer")]
        static void PutMapOnWorldLayerMenu() => PutMapOnWorldLayer(true);

        /// <summary>
        /// 지형 · 수면을 World 레이어로 (충돌 회피 · 발칸 탄 · 조준 시야가 World만 봄). 플레이 시작 때도 자동으로 맞추지만
        /// 씬에 저장해 두면 에디터에서도 같은 상태.
        /// </summary>
        internal static void PutMapOnWorldLayer(bool log)
        {
            if (LayerMask.NameToLayer(WorldLayer.Name) < 0)
            {
                Debug.LogWarning("[DeltaAux] World 레이어 없음 — DeltaAux > Build Flight Test Scene으로 레이어를 만드세요.");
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
            if (log) Debug.Log($"[DeltaAux] 지형 · 수면 {list.Count}개를 World 레이어로" + (list.Count > 0 ? ". 씬을 저장하세요 (Ctrl+S)." : " (이미 모두 World)."));
        }

        /// <summary>
        /// 지금 배치 그대로 이음매만 다시 맞춤 — 캐니언이나 하이트맵 지도를 손으로 올리거나 내려서 틈 · 턱이 생겼을 때.
        /// 맵은 움직이지 않고, 하이트맵 지도 쪽 SeamBand 폭을 캐니언 경계 높이로 다시 이어 붙임 (텍스처 블렌딩도 다시).
        /// 붙은 방향은 두 맵 위치로 자동 판별.
        /// </summary>
        [MenuItem("DeltaAux/Map/Join Canyon + Heightmap Map/Refit Seam (keep current positions)", false, 100)]
        static void RefitSeam()
        {
            if (EditorApplication.isPlaying) { EditorUtility.DisplayDialog("Refit Seam", "플레이를 멈춘 뒤 실행하세요.", "확인"); return; }
            var canyon = FindInactive(Root);
            var old = FindInactive(OldTerrain);
            if (canyon == null || old == null)
            {
                EditorUtility.DisplayDialog("Refit Seam", "씬에 'Canyon Map'과 'Map Terrain'이 둘 다 있어야 합니다.", "확인");
                return;
            }
            var oldT = old.GetComponent<Terrain>();
            var cts = canyon.GetComponentsInChildren<Terrain>(true);
            if (oldT == null || oldT.terrainData == null || cts.Length == 0) return;

            var enemies = RememberEnemies();
            var data = FreshJoinedCopy(old, oldT, out string joined);
            if (data == null) return;

            // 붙은 방향: 캐니언이 하이트맵 지도의 어느 변 바깥에 있나
            Vector3 o = oldT.GetPosition(), S = data.size;
            var cb = TerrainBounds(cts);
            float ox = (cb.center.x - (o.x + S.x * 0.5f)) / ((S.x + cb.size.x) * 0.5f);
            float oz = (cb.center.z - (o.z + S.z * 0.5f)) / ((S.z + cb.size.z) * 0.5f);
            var dir = Mathf.Abs(ox) >= Mathf.Abs(oz) ? new Vector2Int(ox > 0 ? 1 : -1, 0) : new Vector2Int(0, oz > 0 ? 1 : -1);

            string seamInfo = FitSeam(old, oldT, data, canyon, cts, dir, joined);
            ResnapEnemies(enemies);
            PutMapOnWorldLayer(false);
            EditorSceneManager.MarkSceneDirty(old.scene);
            string side = dir.x > 0 ? "동(+X)" : dir.x < 0 ? "서(-X)" : dir.y > 0 ? "북(+Z)" : "남(-Z)";
            Debug.Log($"[DeltaAux] 이음매 다시 맞춤 — 캐니언 {side}쪽, 캐니언 높이 {canyon.transform.position.y:0} m 그대로" +
                      seamInfo + ". 씬을 저장하세요 (Ctrl+S).");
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
        /// 하이트맵 지도 TerrainData를 원본에서 새로 복사(*_joined.asset)해서 씀.
        /// 이전 맞춤에서 높이 범위를 넓히느라 지도를 아래로 옮겼다면, 맞춤 밖 지면이 같은 월드 높이에 오도록 위치를 되돌림.
        /// </summary>
        static TerrainData FreshJoinedCopy(GameObject old, Terrain oldT, out string joined)
        {
            var curData = oldT.terrainData;
            string cur = AssetDatabase.GetAssetPath(curData);
            string orig = cur.EndsWith("_joined.asset") ? cur.Replace("_joined.asset", ".asset") : cur;
            joined = orig.Replace(".asset", "_joined.asset");
            var origData = AssetDatabase.LoadAssetAtPath<TerrainData>(orig);
            if (origData == null) { Debug.LogError($"[DeltaAux] 원본 지형 {orig} 없음"); return null; }

            float newY = oldT.GetPosition().y;
            if (cur != orig && curData != null)
            {
                // 격자 점마다 (지금 월드 높이 − 원본 높이) → 중앙값 = 원본을 놓을 높이 (이음매 띠 점은 소수라 무시됨)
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
        /// 이음매 맞춤 (맵 위치는 그대로): 하이트맵 지도의 SeamBand 폭을 캐니언 경계 높이로 서서히 + 텍스처 블렌딩.
        /// 캐니언 경계가 하이트맵 높이 범위 밖이면 범위를 넓혀서 (지도 높이는 그대로) 턱 없이 이어 붙임.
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
            if (a1 - a0 < 10f) return " — 맞닿는 변이 없어 이음매를 맞추지 않음";
            float inset = 0.5f;
            float canyonSide = cEdge + sgn * inset;   // 캐니언 쪽 경계 바로 안 (손으로 옮겨 틈 · 겹침이 있어도 캐니언 실제 경계)
            Vector3 P(float along, float e) => alongZ ? new Vector3(e, 0f, along) : new Vector3(along, 0f, e);

            // 캐니언 경계 높이 범위 → 하이트맵 높이 범위 밖이면 넓힘
            float tMin = float.MaxValue, tMax = float.MinValue;
            for (int i = 0; i <= 400; i++)
            {
                float? hc = GroundHeight(cts, P(Mathf.Lerp(a0 + inset, a1 - inset, i / 400f), canyonSide));
                if (hc == null) continue;
                tMin = Mathf.Min(tMin, hc.Value);
                tMax = Mathf.Max(tMax, hc.Value);
            }
            if (tMin > tMax) return " — 캐니언 경계 높이를 못 읽어 이음매를 맞추지 않음";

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
                rangeInfo = $", 하이트맵 높이 범위 {S.y:0} m로 넓힘";
            }

            for (int zi = 0; zi < r; zi++)
                for (int xi = 0; xi < r; xi++)
                {
                    float wx = o.x + xi / (float)(r - 1) * S.x, wz = o.z + zi / (float)(r - 1) * S.z;
                    float along = alongZ ? wz : wx, across = alongZ ? wx : wz;
                    float d = Mathf.Abs(edge - across);
                    if (d >= SeamBand) continue;
                    // 변 방향으로 캐니언 폭 밖이면 그만큼 약하게 (끝에서 서서히)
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
            return rangeInfo + texInfo + (gap > 1f ? $" (두 맵 사이 수평 간격 {gap:0} m — 수평 틈은 이걸로 안 메워짐, 맵을 변에 붙이세요)" : "");
        }

        const string CanyonMatPath = "Assets/DeltaAux/Terrain/CanyonTerrain.mat";

        /// <summary>
        /// 캐니언 셰이더는 1 km 밖을 지도 전체 색 지도(_FarTex 등)로 칠함 — 그 기준(_FarMapMin/Size)이 데모 위치라
        /// 캐니언을 옮기면 색이 어긋남. 재질 복사본(Assets/DeltaAux/Terrain/CanyonTerrain.mat)에 지금 위치를 넣어 씀.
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
        /// 이음매 색 블렌딩 (하이트맵 지도 쪽):
        ///   · 위성 색 레이어 밝기 · 색조를 캐니언 평균 색에 맞춤 (레이어 복사본의 diffuse remap)
        ///   · 경계에서 가장 많이 쓰인 캐니언 레이어 3장을 추가 (총 4장 = 1패스, GPU 부담 그대로)
        ///   · SeamBand 폭에서 위성 레이어 → 캐니언 경계의 레이어 비율로 서서히
        /// </summary>
        static string BlendSeamTextures(Terrain oldT, TerrainData data, Terrain[] cts, bool alongZ, float edge,
                                        float a0, float a1, float canyonSide, float inset, string joinedPath)
        {
            var canLayers = cts[0].terrainData.terrainLayers;
            if (canLayers == null || canLayers.Length == 0 || data.terrainLayers.Length == 0) return "";
            Vector3 P(float along, float e) => alongZ ? new Vector3(e, 0f, along) : new Vector3(along, 0f, e);

            // 1) 캐니언 경계를 따라 레이어 비율 (512점)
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

            // 2) 위성 레이어 복사본: 캐니언 평균 색에 맞춤 (원본 레이어는 그대로)
            var sat = data.terrainLayers[0];   // Join이 원본에서 새로 복사하므로 항상 원본 위성 레이어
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
                // 밝기는 다 맞추고 색조는 반만 (위성 사진 느낌은 남김)
                float lumRatio = Lum(canAvg) / Mathf.Max(Lum(satAvg), 1e-3f);
                Vector3 ch = new Vector3(canAvg.r / Mathf.Max(satAvg.r, 1e-3f), canAvg.g / Mathf.Max(satAvg.g, 1e-3f), canAvg.b / Mathf.Max(satAvg.b, 1e-3f));
                Vector3 remap = Vector3.Lerp(Vector3.one * lumRatio, ch, 0.5f);
                remap = new Vector3(Mathf.Clamp(remap.x, 0.4f, 3f), Mathf.Clamp(remap.y, 0.4f, 3f), Mathf.Clamp(remap.z, 0.4f, 3f));
                satCopy.diffuseRemapMax = new Vector4(remap.x, remap.y, remap.z, 1f);
                colorInfo = $", 위성 색 보정 ×({remap.x:0.00}, {remap.y:0.00}, {remap.z:0.00})";
            }
            EditorUtility.SetDirty(satCopy);

            // 3) 레이어: 위성 + 캐니언 3장 (총 4장 = 1패스), 알파맵 해상도 1024 이상 (이음매 부드럽게)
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
            return $", 이음매 텍스처 블렌딩 (캐니언 레이어 {string.Join("·", top.Select(l => canLayers[l].name))}){colorInfo}";
        }

        static float Lum(Color c) => 0.2126f * c.r + 0.7152f * c.g + 0.0722f * c.b;

        /// <summary>텍스처 평균 색 (읽기 불가 텍스처도 — GPU로 64×64로 줄여 읽음).</summary>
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
            if (oldMap == null) { EditorUtility.DisplayDialog("Map", $"씬에 '{OldTerrain}'이 없습니다.", "확인"); return; }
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
