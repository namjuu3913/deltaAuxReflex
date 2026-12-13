using DeltaAux.Flight;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

namespace DeltaAux.EditorTools
{
    /// <summary>
    /// Water (DeltaAux > Map > Water). Uses CanyonEnvironment's water (SM_Water plane + M_Water shader, opaque · single pass, so cheap).
    ///   · Add Canyon Water: across the whole canyon at the same level as the demo scene (child of the canyon → moves with it)
    ///   · Add Water Plane (whole map): one water sheet covering all terrain — raise/lower y for lakes · seas on heightmap maps too
    ///   · the water surface counts as ground (WaterSurface → GroundProbe altitude · radar, thin BoxCollider → collisions · rounds · missiles)
    /// </summary>
    public static class WaterMenu
    {
        const string PrefabPath = "Assets/CanyonEnvironment/Prefabs/SM_Water.prefab";
        const string CanyonRoot = "Canyon Map";
        const string CanyonWaterName = "Canyon Water";
        const string PlaneName = "Water Level";
        // water position in the demo scene (OpenWorldCanyonDemo) — relative to the canyon's southwest corner (WC_Terrain_0_0)
        static readonly Vector3 DemoOffset = new Vector3(4059.5f, 2.1404f, 4066.5f);

        [MenuItem("DeltaAux/Map/Water/Add Canyon Water")]
        static void AddCanyonWaterMenu()
        {
            if (EditorApplication.isPlaying) { EditorUtility.DisplayDialog("Water", "Stop play mode first.", "OK"); return; }
            var canyon = CanyonMapMenu.FindInactive(CanyonRoot);
            if (canyon == null) { EditorUtility.DisplayDialog("Water", "No 'Canyon Map' in the scene (DeltaAux > Map > Use Canyon Map).", "OK"); return; }
            var w = AddCanyonWater(canyon);
            if (w == null) return;
            Selection.activeGameObject = w;
            Debug.Log($"[DeltaAux] Canyon water — surface {w.transform.position.y:0.0} m (same level as the demo). Adjust the level via the y of '{CanyonWaterName}'. Save the scene (Ctrl+S).");
        }

        /// <summary>(Re)creates water at the demo level under the canyon root. Also called from Use Canyon Map.</summary>
        public static GameObject AddCanyonWater(GameObject canyon)
        {
            var prev = canyon.transform.Find(CanyonWaterName);
            if (prev != null) Undo.DestroyObjectImmediate(prev.gameObject);
            var ts = canyon.GetComponentsInChildren<Terrain>(true);
            if (ts.Length == 0) return null;
            Vector2 size = Vector2.zero;
            foreach (var t in ts)
            {
                var lp = t.transform.localPosition;
                size = Vector2.Max(size, new Vector2(lp.x + t.terrainData.size.x, lp.z + t.terrainData.size.z));
            }
            var go = Create(CanyonWaterName, size, canyon.transform);
            if (go == null) return null;
            go.transform.localPosition = DemoOffset;
            return go;
        }

        [MenuItem("DeltaAux/Map/Water/Add Water Plane (whole map)")]
        static void AddPlane()
        {
            if (EditorApplication.isPlaying) { EditorUtility.DisplayDialog("Water", "Stop play mode first.", "OK"); return; }
            var ts = Object.FindObjectsByType<Terrain>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
            if (ts.Length == 0) { EditorUtility.DisplayDialog("Water", "No enabled terrain in the scene.", "OK"); return; }
            var b = new Bounds(ts[0].GetPosition(), Vector3.zero);
            foreach (var t in ts)
            {
                b.Encapsulate(t.GetPosition());
                b.Encapsulate(t.GetPosition() + t.terrainData.size);
            }
            // default level: same height as the canyon water if present, otherwise the lower 10 % of the terrain height range
            float level = b.min.y + b.size.y * 0.1f;
            var cw = GameObject.Find(CanyonWaterName);
            if (cw != null) level = cw.transform.position.y;

            var prev = GameObject.Find(PlaneName);
            if (prev != null) Undo.DestroyObjectImmediate(prev);
            var go = Create(PlaneName, new Vector2(b.size.x, b.size.z), null);
            if (go == null) return;
            go.transform.position = new Vector3(b.center.x, level, b.center.z);
            Selection.activeGameObject = go;
            Debug.Log($"[DeltaAux] Water surface {b.size.x / 1000f:0.0} × {b.size.z / 1000f:0.0} km, height {level:0} m — move the y of '{PlaneName}' to adjust the level " +
                      "(dragging it up/down in the Scene view fills from the lowest areas). Save the scene (Ctrl+S).");
        }

        const string MatPath = "Assets/DeltaAux/Terrain/Water.mat";
        const string NormalTex = "Assets/CanyonEnvironment/Textures/Water/T_Water_Wave_Normal.png";
        const string FoamTex = "Assets/CanyonEnvironment/Textures/Water/T_Water_Wave_Noise_01.png";

        /// <summary>
        /// DeltaAux/Water shader material (Assets/DeltaAux/Terrain/Water.mat — created if missing; color · ripples are adjusted in this material).
        /// The canyon's M_Water is an Unreal-converted shader and renders almost black in Unity → not used.
        /// </summary>
        static Material WaterMaterial()
        {
            var mat = AssetDatabase.LoadAssetAtPath<Material>(MatPath);
            if (mat != null) return mat;
            var shader = Shader.Find("DeltaAux/Water");
            if (shader == null) { Debug.LogError("[DeltaAux] DeltaAux/Water shader not found"); return null; }
            mat = new Material(shader) { name = "Water" };
            var n = AssetDatabase.LoadAssetAtPath<Texture2D>(NormalTex);
            var f = AssetDatabase.LoadAssetAtPath<Texture2D>(FoamTex);
            if (n != null) mat.SetTexture("_NormalMap", n);
            if (f != null) mat.SetTexture("_FoamTex", f);
            AssetDatabase.CreateAsset(mat, MatPath);
            return mat;
        }

        [MenuItem("DeltaAux/Map/Water/Refresh Water Material")]
        static void Refresh()
        {
            var mat = WaterMaterial();
            if (mat == null) return;
            int n = 0;
            foreach (var w in Object.FindObjectsByType<WaterSurface>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                foreach (var r in w.GetComponentsInChildren<MeshRenderer>(true))
                {
                    Undo.RecordObject(r, "Water Material");
                    r.sharedMaterials = new[] { mat };
                    r.shadowCastingMode = ShadowCastingMode.Off;
                    n++;
                }
            EditorSceneManager.MarkSceneDirty(EditorSceneManager.GetActiveScene());
            Selection.activeObject = mat;
            Debug.Log($"[DeltaAux] DeltaAux/Water material on {n} water object(s) — adjust color · depth · ripples in {MatPath}. Save the scene (Ctrl+S).");
        }

        [MenuItem("DeltaAux/Map/Water/Remove All Water")]
        static void RemoveAll()
        {
            int n = 0;
            foreach (var w in Object.FindObjectsByType<WaterSurface>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                Undo.DestroyObjectImmediate(w.gameObject);
                n++;
            }
            EditorSceneManager.MarkSceneDirty(EditorSceneManager.GetActiveScene());
            Debug.Log($"[DeltaAux] Removed {n} water object(s). Save the scene (Ctrl+S).");
        }

        /// <summary>
        /// Water object: an SM_Water mesh (stretched by size) under a root (WaterSurface + thin BoxCollider, size 1).
        /// Casts no shadows (an 8 km plane shadow is pointlessly expensive).
        /// </summary>
        static GameObject Create(string name, Vector2 size, Transform parent)
        {
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath);
            if (prefab == null)
            {
                EditorUtility.DisplayDialog("Water", $"{PrefabPath} not found. Import the CanyonEnvironment asset.", "OK");
                return null;
            }
            var srcMf = prefab.GetComponentInChildren<MeshFilter>(true);
            var srcMr = prefab.GetComponentInChildren<MeshRenderer>(true);
            if (srcMf == null || srcMf.sharedMesh == null || srcMr == null) return null;

            var root = new GameObject(name);
            Undo.RegisterCreatedObjectUndo(root, "Add Water");
            if (parent != null) root.transform.SetParent(parent, false);
            root.isStatic = true;

            var surf = new GameObject("Surface");
            surf.transform.SetParent(root.transform, false);
            surf.isStatic = true;
            surf.AddComponent<MeshFilter>().sharedMesh = srcMf.sharedMesh;
            var mr = surf.AddComponent<MeshRenderer>();
            var mat = WaterMaterial();
            mr.sharedMaterials = mat != null ? new[] { mat } : srcMr.sharedMaterials;
            mr.shadowCastingMode = ShadowCastingMode.Off;
            mr.receiveShadows = true;
            Vector3 mb = srcMf.sharedMesh.bounds.size;
            surf.transform.localScale = new Vector3(size.x / Mathf.Max(mb.x, 1e-4f), 1f, size.y / Mathf.Max(mb.z, 1e-4f));
            Vector3 mc = srcMf.sharedMesh.bounds.center;
            surf.transform.localPosition = new Vector3(-mc.x * surf.transform.localScale.x, 0f, -mc.z * surf.transform.localScale.z);

            var col = root.AddComponent<BoxCollider>();
            col.size = new Vector3(size.x, 1f, size.y);
            col.center = new Vector3(0f, -0.5f, 0f);
            root.AddComponent<WaterSurface>();
            int world = LayerMask.NameToLayer(WorldLayer.Name);
            if (world >= 0) root.layer = surf.layer = world;   // collision avoidance · rounds see the water surface

            EditorSceneManager.MarkSceneDirty(root.scene);
            return root;
        }
    }
}
