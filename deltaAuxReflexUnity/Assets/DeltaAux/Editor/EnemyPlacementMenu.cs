using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace DeltaAux.EditorTools
{
    /// <summary>
    /// Manual enemy placement (DeltaAux > Place Enemy > Bot / Launcher / SAM Site / SPAAG / MANPADS / Air Defense Group).
    /// Places and selects a prefab where the Scene view center points (groundHeight m above the terrain if it hits terrain, otherwise 150 m in front of the camera).
    /// Placed enemies are grouped under "Placed Enemies" and keep their prefab link (editing the prefab updates them).
    /// Dragging a prefab from the Project window (Assets/DeltaAux/Prefabs) into the Scene view works the same way.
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

        /// <summary>SAM site — directly on the ground (the SamSite prefab is built by DeltaAux > Combat > Build Missile Assets).</summary>
        [MenuItem("DeltaAux/Place Enemy/SAM Site")]
        static void PlaceSam()
        {
            if (AssetDatabase.LoadAssetAtPath<GameObject>($"{PrefabDir}/SamSite.prefab") == null) CombatAssetsMenu.BuildAssets();
            Place("SamSite", 0f);
        }

        /// <summary>Self-propelled AA gun (radar/optical twin cannon, 2 km) — directly on the ground.</summary>
        [MenuItem("DeltaAux/Place Enemy/SPAAG")]
        static void PlaceSpaag()
        {
            EnsureAirDefensePrefabs();
            Place("Spaag", 0f);
        }

        /// <summary>MANPADS gunner (passive IR, 3 km) — directly on the ground.</summary>
        [MenuItem("DeltaAux/Place Enemy/MANPADS")]
        static void PlaceManpads()
        {
            EnsureAirDefensePrefabs();
            Place("Manpads", 0f);
        }

        /// <summary>
        /// Test air defense position: a SAM site + 2 SPAAGs ahead on either side + 2 MANPADS between them (layered air defense) where the Scene view points.
        /// Faces toward the player. Each unit is snapped to the ground.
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

        /// <summary>Ground at that horizontal position (unchanged if there is no terrain).</summary>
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
                EditorUtility.DisplayDialog("Place Enemy", "Changes in play mode are not saved to the scene. Stop play mode before placing.", "OK");
                return null;
            }
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>($"{PrefabDir}/{prefabName}.prefab");
            if (prefab == null)
            {
                EditorUtility.DisplayDialog("Place Enemy", $"{PrefabDir}/{prefabName}.prefab not found. Run DeltaAux > Build Flight Test Scene once.", "OK");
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
            if (player != null)   // face the player (horizontal direction only — so ground sites do not tilt)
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
        /// Moves the player start (+ respawn after being shot down) to the Scene view center: PlayerHeight m above the ground if there is terrain,
        /// nose direction = the horizontal direction the Scene view camera looks. The cockpit · monitor · UI are under PlayerShip and move with it.
        /// </summary>
        [MenuItem("DeltaAux/Move Player Spawn Here")]
        static void MovePlayer()
        {
            if (EditorApplication.isPlaying) return;
            var player = GameObject.Find("PlayerShip");
            if (player == null)
            {
                EditorUtility.DisplayDialog("Player Spawn", "No PlayerShip in the scene.", "OK");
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
            return sv.pivot;   // center the Scene view is looking at
        }
    }
}
