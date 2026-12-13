using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace DeltaAux.EditorTools
{
    /// <summary>
    /// Heightmap (PNG) → scene terrain (DeltaAux > Map Terrain From Heightmap).
    /// For assets like Real World Heightmaps V2: each folder has T_HeightMap (16-bit) · T_ColorMap · T_NormalMap.
    ///   · switches the heightmap import settings for terrain use (linear · readable · R16 uncompressed)
    ///   · saves TerrainData (heights) + TerrainLayer (color · normal as one sheet over the whole terrain) + URP terrain material to Assets/DeltaAux/Terrain/
    ///   · places the terrain center under PlayerShip and adjusts height so the center ground is clearance below the ship
    ///   · replaces an existing "Map Terrain" (Undo supported)
    /// </summary>
    public sealed class MapTerrainBuilder : EditorWindow
    {
        const string OutDir = "Assets/DeltaAux/Terrain";
        const string TerrainName = "Map Terrain";

        Texture2D heightMap, colorMap, normalMap;
        float size = 10000f, height = 1500f, clearance = 300f;
        int resolution = 2049;
        bool normalize = true;

        [MenuItem("DeltaAux/Map Terrain From Heightmap...")]
        static void Open()
        {
            var w = GetWindow<MapTerrainBuilder>("Map Terrain");
            w.minSize = new Vector2(380f, 300f);
            if (w.heightMap == null) w.PickFolder("Assets/RealWorldHeightmapsV2/Heightmaps/1");
        }

        void PickFolder(string dir)
        {
            heightMap = AssetDatabase.LoadAssetAtPath<Texture2D>($"{dir}/T_HeightMap.png");
            colorMap = AssetDatabase.LoadAssetAtPath<Texture2D>($"{dir}/T_ColorMap.png");
            normalMap = AssetDatabase.LoadAssetAtPath<Texture2D>($"{dir}/T_NormalMap.png");
        }

        void OnGUI()
        {
            EditorGUILayout.LabelField("Heightmap → Terrain", EditorStyles.boldLabel);
            EditorGUI.BeginChangeCheck();
            heightMap = (Texture2D)EditorGUILayout.ObjectField("Height Map", heightMap, typeof(Texture2D), false);
            if (EditorGUI.EndChangeCheck() && heightMap != null)
            {
                // color · normal from the same folder automatically
                string dir = Path.GetDirectoryName(AssetDatabase.GetAssetPath(heightMap)).Replace('\\', '/');
                var c = AssetDatabase.LoadAssetAtPath<Texture2D>($"{dir}/T_ColorMap.png");
                var n = AssetDatabase.LoadAssetAtPath<Texture2D>($"{dir}/T_NormalMap.png");
                if (c != null) colorMap = c;
                if (n != null) normalMap = n;
            }
            colorMap = (Texture2D)EditorGUILayout.ObjectField("Color Map", colorMap, typeof(Texture2D), false);
            normalMap = (Texture2D)EditorGUILayout.ObjectField("Normal Map", normalMap, typeof(Texture2D), false);
            EditorGUILayout.Space();
            size = EditorGUILayout.FloatField(new GUIContent("Size (m)", "width · length"), size);
            height = EditorGUILayout.FloatField(new GUIContent("Height (m)", "lowest ~ highest point"), height);
            resolution = EditorGUILayout.IntPopup("Heightmap Resolution", resolution, new[] { "1025", "2049", "4097" }, new[] { 1025, 2049, 4097 });
            normalize = EditorGUILayout.Toggle(new GUIContent("Normalize", "stretch the heightmap's min ~ max to 0 ~ Height"), normalize);
            clearance = EditorGUILayout.FloatField(new GUIContent("Clearance (m)", "terrain center ground ~ ship height"), clearance);
            EditorGUILayout.Space();
            using (new EditorGUI.DisabledScope(heightMap == null || EditorApplication.isPlaying))
                if (GUILayout.Button("Build Terrain", GUILayout.Height(30f))) Build();
            EditorGUILayout.HelpBox("To switch folders (1~20), drag another folder's T_HeightMap into the Height Map field. Color · normal are found automatically in the same folder.", MessageType.Info);
        }

        void Build()
        {
            EditorUtility.DisplayProgressBar("Map Terrain", "Reading heightmap…", 0.1f);
            try
            {
                string hPath = AssetDatabase.GetAssetPath(heightMap);
                PrepareHeightImport(hPath);
                heightMap = AssetDatabase.LoadAssetAtPath<Texture2D>(hPath);
                if (colorMap != null) PrepareColorImport(AssetDatabase.GetAssetPath(colorMap), false);
                if (normalMap != null) PrepareColorImport(AssetDatabase.GetAssetPath(normalMap), true);

                float[,] h = ReadHeights(heightMap, resolution, normalize);
                EditorUtility.DisplayProgressBar("Map Terrain", "Building terrain…", 0.6f);

                Directory.CreateDirectory(OutDir);
                string tag = Path.GetFileName(Path.GetDirectoryName(hPath));
                var data = new TerrainData { heightmapResolution = resolution };
                data.size = new Vector3(size, height, size);
                data.SetHeights(0, 0, h);
                data.baseMapResolution = 1024;
                if (colorMap != null)
                {
                    var layer = new TerrainLayer
                    {
                        diffuseTexture = colorMap,
                        normalMapTexture = normalMap,
                        tileSize = new Vector2(size, size),   // one sheet over the whole terrain
                        tileOffset = Vector2.zero,
                        smoothness = 0f,
                        metallic = 0f,
                    };
                    CreateOrReplace(layer, $"{OutDir}/MapLayer_{tag}.terrainlayer");
                    data.terrainLayers = new[] { AssetDatabase.LoadAssetAtPath<TerrainLayer>($"{OutDir}/MapLayer_{tag}.terrainlayer") };
                }
                CreateOrReplace(data, $"{OutDir}/MapTerrain_{tag}.asset");
                data = AssetDatabase.LoadAssetAtPath<TerrainData>($"{OutDir}/MapTerrain_{tag}.asset");

                var old = GameObject.Find(TerrainName);
                if (old != null) Undo.DestroyObjectImmediate(old);
                var go = Terrain.CreateTerrainGameObject(data);
                go.name = TerrainName;
                Undo.RegisterCreatedObjectUndo(go, "Build Map Terrain");
                var terrain = go.GetComponent<Terrain>();
                terrain.materialTemplate = TerrainMaterial();
                terrain.drawInstanced = true;
                terrain.heightmapPixelError = 3f;
                terrain.basemapDistance = 3000f;

                // terrain center under the ship
                var ship = GameObject.Find("PlayerShip");
                Vector3 p = ship != null ? ship.transform.position : Vector3.zero;
                float center = data.GetInterpolatedHeight(0.5f, 0.5f);
                go.transform.position = new Vector3(p.x - size * 0.5f, p.y - clearance - center, p.z - size * 0.5f);

                Selection.activeGameObject = go;
                EditorSceneManager.MarkSceneDirty(go.scene);
                Debug.Log($"[DeltaAux] Map Terrain ({tag}) {size:0} × {size:0} m, height {height:0} m — {clearance:0} m below the ship. Save the scene.");
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }
        }

        static void CreateOrReplace(Object obj, string path)
        {
            if (AssetDatabase.LoadAssetAtPath<Object>(path) != null) AssetDatabase.DeleteAsset(path);
            AssetDatabase.CreateAsset(obj, path);
        }

        static Material TerrainMaterial()
        {
            string path = $"{OutDir}/MapTerrain.mat";
            var m = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (m != null) return m;
            var sh = Shader.Find("Universal Render Pipeline/Terrain/Lit");
            if (sh == null) return null;
            m = new Material(sh);
            AssetDatabase.CreateAsset(m, path);
            return m;
        }

        /// <summary>For reading heights: linear · readable · R16 uncompressed · original size.</summary>
        static void PrepareHeightImport(string path)
        {
            var ti = (TextureImporter)AssetImporter.GetAtPath(path);
            var ps = ti.GetDefaultPlatformTextureSettings();
            if (ti.isReadable && !ti.sRGBTexture && ps.format == TextureImporterFormat.R16 && ti.maxTextureSize >= 8192 && !ti.mipmapEnabled) return;
            ti.textureType = TextureImporterType.Default;
            ti.sRGBTexture = false;
            ti.isReadable = true;
            ti.mipmapEnabled = false;
            ti.npotScale = TextureImporterNPOTScale.None;
            ti.maxTextureSize = 8192;
            ps.format = TextureImporterFormat.R16;
            ps.textureCompression = TextureImporterCompression.Uncompressed;
            ps.maxTextureSize = 8192;
            ti.SetPlatformTextureSettings(ps);
            ti.SaveAndReimport();
        }

        /// <summary>Color · normal: up to 4096 since one sheet covers the terrain; normal uses the normal map type.</summary>
        static void PrepareColorImport(string path, bool normal)
        {
            var ti = (TextureImporter)AssetImporter.GetAtPath(path);
            bool changed = false;
            if (normal && ti.textureType != TextureImporterType.NormalMap) { ti.textureType = TextureImporterType.NormalMap; changed = true; }
            if (ti.maxTextureSize < 4096) { ti.maxTextureSize = 4096; changed = true; }
            if (changed) ti.SaveAndReimport();
        }

        /// <summary>Heightmap → terrain heights (res × res, 0..1, [z, x]). Bilinear resampling.</summary>
        static float[,] ReadHeights(Texture2D tex, int res, bool normalize)
        {
            int w = tex.width, hgt = tex.height;
            var src = new float[w * hgt];
            if (tex.format == TextureFormat.R16)
            {
                var raw = tex.GetPixelData<ushort>(0);
                for (int i = 0; i < src.Length; i++) src[i] = raw[i] / 65535f;
            }
            else
            {
                var px = tex.GetPixels();
                for (int i = 0; i < src.Length; i++) src[i] = px[i].r;
            }
            float lo = 1f, hi = 0f;
            if (normalize)
                foreach (float v in src) { if (v < lo) lo = v; if (v > hi) hi = v; }
            float span = normalize && hi > lo ? hi - lo : 1f;
            if (!normalize || hi <= lo) lo = 0f;

            var h = new float[res, res];
            for (int z = 0; z < res; z++)
            {
                float fy = (float)z / (res - 1) * (hgt - 1);
                int y0 = Mathf.Min((int)fy, hgt - 2);
                float ty = fy - y0;
                for (int x = 0; x < res; x++)
                {
                    float fx = (float)x / (res - 1) * (w - 1);
                    int x0 = Mathf.Min((int)fx, w - 2);
                    float tx = fx - x0;
                    int i0 = y0 * w + x0, i1 = i0 + w;
                    float v = Mathf.Lerp(Mathf.Lerp(src[i0], src[i0 + 1], tx), Mathf.Lerp(src[i1], src[i1 + 1], tx), ty);
                    h[z, x] = Mathf.Clamp01((v - lo) / span);
                }
            }
            return h;
        }
    }
}
