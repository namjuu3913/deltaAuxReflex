using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace DeltaAux.EditorTools
{
    /// <summary>
    /// 적 직접 배치 (DeltaAux > Place Enemy > Bot / Launcher / SAM Site / SPAAG / MANPADS / Air Defense Group).
    /// Scene 뷰 가운데가 가리키는 곳(지형에 닿으면 그 위 groundHeight m, 아니면 카메라 앞 150 m)에 프리팹을 놓고 선택한다.
    /// 놓인 적은 "Placed Enemies" 아래에 모이고, 프리팹 연결이 유지된다 (프리팹을 고치면 같이 바뀜).
    /// 프리팹을 Project 창(Assets/DeltaAux/Prefabs)에서 Scene 뷰로 직접 끌어 놓아도 똑같이 동작한다.
    /// </summary>
    public static class EnemyPlacementMenu
    {
        const string PrefabDir = "Assets/DeltaAux/Prefabs";
        const string RootName = "Placed Enemies";
        const float GroundHeight = 40f, FreeDistance = 150f;

        [MenuItem("DeltaAux/Place Enemy/Bot")]
        static void PlaceBot() => Place("EnemyBot");

        [MenuItem("DeltaAux/Place Enemy/Launcher")]
        static void PlaceLauncher() => Place("EnemyLauncher");

        /// <summary>지대공 포대 — 지면 위에 바로 (SamSite 프리팹은 DeltaAux > Combat > Build Missile Assets가 만듦).</summary>
        [MenuItem("DeltaAux/Place Enemy/SAM Site")]
        static void PlaceSam()
        {
            if (AssetDatabase.LoadAssetAtPath<GameObject>($"{PrefabDir}/SamSite.prefab") == null) CombatAssetsMenu.BuildAssets();
            Place("SamSite", 0f);
        }

        /// <summary>자주 대공포 (레이더/광학 쌍열포, 2 km) — 지면 위에 바로.</summary>
        [MenuItem("DeltaAux/Place Enemy/SPAAG")]
        static void PlaceSpaag()
        {
            EnsureAirDefensePrefabs();
            Place("Spaag", 0f);
        }

        /// <summary>MANPADS 사수 (패시브 IR, 3 km) — 지면 위에 바로.</summary>
        [MenuItem("DeltaAux/Place Enemy/MANPADS")]
        static void PlaceManpads()
        {
            EnsureAirDefensePrefabs();
            Place("Manpads", 0f);
        }

        /// <summary>
        /// 시험용 방공 진지: Scene 뷰가 가리키는 곳에 SAM 포대 + 앞쪽 양옆 SPAAG 2대 + 그 사이 MANPADS 2명 (층층 방공).
        /// 플레이어 쪽을 앞으로 둠. 각 유닛은 지면에 붙임.
        /// </summary>
        [MenuItem("DeltaAux/Place Enemy/Air Defense Group (SAM + SPAAG + MANPADS)")]
        static void PlaceGroup()
        {
            EnsureAirDefensePrefabs();
            var sam = Place("SamSite", 0f);
            if (sam == null) return;
            var c = sam.transform;
            Vector3 fwd = c.forward, right = c.right;
            var placed = new System.Collections.Generic.List<GameObject> { sam };
            foreach (var (name, off) in new[]
            {
                ("Spaag", fwd * 350f + right * 250f), ("Spaag", fwd * 350f - right * 250f),
                ("Manpads", fwd * 600f + right * 80f), ("Manpads", fwd * 600f - right * 120f),
            })
            {
                var go = Place(name, 0f, Ground(c.position + off));
                if (go != null) placed.Add(go);
            }
            Selection.objects = placed.ToArray();
        }

        static void EnsureAirDefensePrefabs()
        {
            if (AssetDatabase.LoadAssetAtPath<GameObject>($"{PrefabDir}/Spaag.prefab") == null
                || AssetDatabase.LoadAssetAtPath<GameObject>($"{PrefabDir}/Manpads.prefab") == null
                || AssetDatabase.LoadAssetAtPath<GameObject>($"{PrefabDir}/SamSite.prefab") == null)
                CombatAssetsMenu.BuildAssets();
        }

        /// <summary>그 수평 위치의 지면 (지형이 없으면 그대로).</summary>
        static Vector3 Ground(Vector3 p)
        {
            var ray = new Ray(new Vector3(p.x, p.y + 5000f, p.z), Vector3.down);
            foreach (var t in Terrain.activeTerrains)
            {
                var col = t.GetComponent<TerrainCollider>();
                if (col != null && col.Raycast(ray, out var hit, 20000f)) return hit.point;
            }
            return p;
        }

        static GameObject Place(string prefabName, float groundHeight = GroundHeight, Vector3? at = null)
        {
            if (EditorApplication.isPlaying)
            {
                EditorUtility.DisplayDialog("Place Enemy", "플레이 모드에서는 씬에 저장되지 않습니다. 재생을 멈춘 뒤 배치하세요.", "확인");
                return null;
            }
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>($"{PrefabDir}/{prefabName}.prefab");
            if (prefab == null)
            {
                EditorUtility.DisplayDialog("Place Enemy", $"{PrefabDir}/{prefabName}.prefab이 없습니다. DeltaAux > Build Flight Test Scene을 한 번 실행하세요.", "확인");
                return null;
            }
            var root = GameObject.Find(RootName);
            if (root == null)
            {
                root = new GameObject(RootName);
                Undo.RegisterCreatedObjectUndo(root, "Create Placed Enemies");
            }

            var go = (GameObject)PrefabUtility.InstantiatePrefab(prefab, root.transform);
            go.transform.position = at ?? DropPoint(groundHeight);
            var player = GameObject.Find("PlayerShip");
            if (player != null)   // 플레이어 쪽을 보게 (수평 방향만 — 지상 포대가 기울지 않게)
            {
                Vector3 d = player.transform.position - go.transform.position;
                d.y = 0f;
                if (d.sqrMagnitude > 1f) go.transform.rotation = Quaternion.LookRotation(d);
            }
            go.name = $"{prefabName} {root.transform.childCount:00}";
            Undo.RegisterCreatedObjectUndo(go, "Place Enemy");
            Selection.activeGameObject = go;
            EditorSceneManager.MarkSceneDirty(go.scene);
            return go;
        }

        /// <summary>
        /// 플레이어 시작(+ 격추 후 리스폰) 위치를 Scene 뷰 가운데로: 지형이 있으면 그 지면 위 PlayerHeight m,
        /// 기수 방향 = Scene 뷰 카메라가 보는 수평 방향. 콕핏 · 모니터 · UI는 PlayerShip 아래라 같이 옮겨짐.
        /// </summary>
        [MenuItem("DeltaAux/Move Player Spawn Here")]
        static void MovePlayer()
        {
            if (EditorApplication.isPlaying) return;
            var player = GameObject.Find("PlayerShip");
            if (player == null)
            {
                EditorUtility.DisplayDialog("Player Spawn", "씬에 PlayerShip이 없습니다.", "확인");
                return;
            }
            Undo.RecordObject(player.transform, "Move Player Spawn");
            player.transform.position = DropPoint(PlayerHeight);
            var sv = SceneView.lastActiveSceneView;
            if (sv != null && sv.camera != null)
            {
                Vector3 f = sv.camera.transform.forward;
                f.y = 0f;
                if (f.sqrMagnitude > 1e-4f) player.transform.rotation = Quaternion.LookRotation(f.normalized);
            }
            Selection.activeGameObject = player;
            EditorSceneManager.MarkSceneDirty(player.scene);
        }

        const float PlayerHeight = 150f;

        static Vector3 DropPoint(float groundHeight = GroundHeight)
        {
            var sv = SceneView.lastActiveSceneView;
            if (sv == null || sv.camera == null) return Vector3.forward * FreeDistance;
            var cam = sv.camera.transform;
            var ray = new Ray(cam.position, cam.forward);
            foreach (var t in Terrain.activeTerrains)
            {
                var col = t.GetComponent<TerrainCollider>();
                if (col != null && col.Raycast(ray, out var hit, 50000f)) return hit.point + Vector3.up * groundHeight;
            }
            return sv.pivot;   // Scene 뷰가 보고 있는 중심
        }
    }
}
