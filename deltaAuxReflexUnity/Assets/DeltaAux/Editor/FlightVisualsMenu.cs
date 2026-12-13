using System.Collections.Generic;
using DeltaAux.Flight;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace DeltaAux.EditorTools
{
    /// <summary>
    /// Visual improvements for flight (DeltaAux > Lighting > Flight Visuals). Applies to the current scene + the active URP settings · save the scene afterwards.
    ///   · post-processing: enabled on MainCamera with a global Volume (Assets/DeltaAux/Settings/FlightPost.asset)
    ///       ACES tonemapping (so the HDR sky · sun do not blow out white) + mild bloom + a little contrast · saturation
    ///       VR motion-sickness effects (vignette · motion blur · chromatic aberration · lens distortion · depth of field) are left out
    ///   · shadows: distance 50 m → 2.5 km, 4 cascades (so canyon wall · rock shadows show at flight altitude)
    ///   · terrain casts shadows too (TerrainPerformance)
    /// If Enviro is installed, turn clouds off with DeltaAux > Lighting > Enviro Clouds Off.
    /// </summary>
    public static class FlightVisualsMenu
    {
        const string ProfileDir = "Assets/DeltaAux/Settings";
        const string ProfilePath = ProfileDir + "/FlightPost.asset";
        const string VolumeName = "Flight Post Volume";

        [MenuItem("DeltaAux/Lighting/Flight Visuals")]
        static void Apply()
        {
            if (EditorApplication.isPlaying) { EditorUtility.DisplayDialog("Flight Visuals", "Stop play mode first.", "OK"); return; }

            var profile = Profile();

            // global Volume
            GameObject volGo = null;
            foreach (var v in Object.FindObjectsByType<Volume>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                if (v.name == VolumeName) volGo = v.gameObject;
            if (volGo == null)
            {
                volGo = new GameObject(VolumeName);
                Undo.RegisterCreatedObjectUndo(volGo, "Flight Visuals");
                var vol = volGo.AddComponent<Volume>();
                vol.isGlobal = true;
                vol.priority = 10f;
            }
            volGo.GetComponent<Volume>().sharedProfile = profile;

            // post-processing on the outside scenery camera
            int cams = 0;
            foreach (var c in Object.FindObjectsByType<Camera>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                if (!c.CompareTag("MainCamera") || c.targetTexture != null) continue;
                var data = c.GetUniversalAdditionalCameraData();
                Undo.RecordObject(data, "Flight Visuals");
                data.renderPostProcessing = true;
                data.antialiasing = AntialiasingMode.None;   // MSAA is sharper in VR (SMAA · FXAA blur)
                Undo.RecordObject(c, "Flight Visuals");
                c.allowHDR = true;
                EditorUtility.SetDirty(data);
                cams++;
            }

            int rp = ApplyShadows();

            // terrain shadows
            foreach (var tp in Object.FindObjectsByType<TerrainPerformance>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                Undo.RecordObject(tp, "Flight Visuals");
                tp.Apply();
                EditorUtility.SetDirty(tp);
            }

            EditorSceneManager.MarkSceneDirty(EditorSceneManager.GetActiveScene());
            Selection.activeObject = profile;
            Debug.Log($"[DeltaAux] Flight Visuals — post-processing on {cams} camera(s), shadow settings on {rp} URP asset(s). " +
                      $"Adjust Volume values in {ProfilePath}. Save the scene (Ctrl+S).");
        }

        static VolumeProfile Profile()
        {
            var profile = AssetDatabase.LoadAssetAtPath<VolumeProfile>(ProfilePath);
            if (profile != null) return profile;
            if (!AssetDatabase.IsValidFolder(ProfileDir)) AssetDatabase.CreateFolder("Assets/DeltaAux", "Settings");
            profile = ScriptableObject.CreateInstance<VolumeProfile>();
            AssetDatabase.CreateAsset(profile, ProfilePath);

            var tone = Add<Tonemapping>(profile);
            tone.mode.Override(TonemappingMode.ACES);

            var bloom = Add<Bloom>(profile);
            bloom.threshold.Override(1.1f);
            bloom.intensity.Override(0.35f);
            bloom.scatter.Override(0.6f);
            bloom.highQualityFiltering.Override(false);

            var color = Add<ColorAdjustments>(profile);
            color.postExposure.Override(0.1f);
            color.contrast.Override(12f);
            color.saturation.Override(8f);

            var smh = Add<ShadowsMidtonesHighlights>(profile);   // slightly bluish shadows → more depth
            smh.shadows.Override(new Vector4(0.96f, 0.98f, 1.05f, 0f));
            smh.highlights.Override(new Vector4(1.03f, 1.01f, 0.97f, 0f));

            EditorUtility.SetDirty(profile);
            AssetDatabase.SaveAssets();
            return profile;
        }

        static T Add<T>(VolumeProfile profile) where T : VolumeComponent
        {
            var c = profile.Add<T>(true);
            c.name = typeof(T).Name;
            c.hideFlags = HideFlags.HideInInspector | HideFlags.HideInHierarchy;
            AssetDatabase.AddObjectToAsset(c, profile);
            return c;
        }

        /// <summary>Shadows of the URP assets in use: for flight distances.</summary>
        static int ApplyShadows()
        {
            var assets = new HashSet<RenderPipelineAsset>();
            if (GraphicsSettings.defaultRenderPipeline != null) assets.Add(GraphicsSettings.defaultRenderPipeline);
            for (int i = 0; i < QualitySettings.count; i++)
            {
                var a = QualitySettings.GetRenderPipelineAssetAt(i);
                if (a != null) assets.Add(a);
            }
            int n = 0;
            foreach (var a in assets)
            {
                if (!(a is UniversalRenderPipelineAsset)) continue;
                var so = new SerializedObject(a);
                Set(so, "m_ShadowDistance", p => p.floatValue = 2500f);
                Set(so, "m_ShadowCascadeCount", p => p.intValue = 4);
                // concentrate resolution near the camera: 0–50 m · 50–250 m · 250–900 m · 900–2500 m
                Set(so, "m_Cascade4Split", p => p.vector3Value = new Vector3(0.02f, 0.1f, 0.36f));
                Set(so, "m_MainLightShadowmapResolution", p => p.intValue = 4096);
                Set(so, "m_ShadowDepthBias", p => p.floatValue = 1f);
                Set(so, "m_ShadowNormalBias", p => p.floatValue = 1f);
                Set(so, "m_SoftShadowQuality", p => p.intValue = 2);   // Medium
                Set(so, "m_SupportsHDR", p => p.boolValue = true);
                so.ApplyModifiedProperties();
                EditorUtility.SetDirty(a);
                n++;
            }
            AssetDatabase.SaveAssets();
            return n;
        }

        static void Set(SerializedObject so, string name, System.Action<SerializedProperty> set)
        {
            var p = so.FindProperty(name);
            if (p != null) set(p);
        }
    }
}
