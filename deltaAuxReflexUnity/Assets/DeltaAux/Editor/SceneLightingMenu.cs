using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

namespace DeltaAux.EditorTools
{
    /// <summary>
    /// Switch scene lighting (DeltaAux > Lighting > Night / Day). Applies to the open scene · supports Undo · save the scene afterwards.
    ///   Night: night sky skybox (DeltaAux/NightSky — stars · moon · Milky Way, Materials/NightSky.mat) +
    ///          scene Directional Light = moonlight (dim and bluish, from the moon direction) + dark ambient · reflections + light night fog
    ///   Day:   restores the Unity default sky (Skybox/Procedural) · sun · ambient light
    /// Sky look (star count · brightness · moon size · Milky Way) is in Materials/NightSky.mat.
    /// </summary>
    public static class SceneLightingMenu
    {
        const string NightMatPath = "Assets/DeltaAux/Materials/NightSky.mat";
        static readonly Vector3 MoonDir = new Vector3(0.35f, 0.45f, 0.82f);   // direction of the moon (world)

        [MenuItem("DeltaAux/Lighting/Night")]
        public static void Night()
        {
            var mat = NightSkyMaterial();
            RenderSettings.skybox = mat;
            RenderSettings.ambientMode = AmbientMode.Trilight;
            RenderSettings.ambientSkyColor = new Color(0.05f, 0.065f, 0.11f);
            RenderSettings.ambientEquatorColor = new Color(0.035f, 0.04f, 0.06f);
            RenderSettings.ambientGroundColor = new Color(0.012f, 0.012f, 0.016f);
            RenderSettings.defaultReflectionMode = DefaultReflectionMode.Skybox;
            RenderSettings.reflectionIntensity = 0.25f;
            RenderSettings.fog = true;
            RenderSettings.fogMode = FogMode.ExponentialSquared;
            RenderSettings.fogColor = new Color(0.02f, 0.028f, 0.045f);
            RenderSettings.fogDensity = 0.00012f;

            var sun = MainLight();
            Undo.RecordObject(sun, "Night Lighting");
            Undo.RecordObject(sun.transform, "Night Lighting");
            sun.name = "Moonlight";
            sun.color = new Color(0.62f, 0.72f, 1f);
            sun.intensity = 0.18f;
            sun.shadows = LightShadows.Soft;
            sun.shadowStrength = 0.6f;
            sun.transform.rotation = Quaternion.LookRotation(-MoonDir.normalized);   // shines from the moon side
            RenderSettings.sun = sun;
            Finish();
        }

        [MenuItem("DeltaAux/Lighting/Day")]
        public static void Day()
        {
            RenderSettings.skybox = AssetDatabase.GetBuiltinExtraResource<Material>("Default-Skybox.mat");
            RenderSettings.ambientMode = AmbientMode.Skybox;
            RenderSettings.ambientIntensity = 1f;
            RenderSettings.reflectionIntensity = 1f;
            RenderSettings.fog = false;
            var sun = MainLight();
            Undo.RecordObject(sun, "Day Lighting");
            Undo.RecordObject(sun.transform, "Day Lighting");
            sun.name = "Directional Light";
            sun.color = new Color(1f, 0.956f, 0.839f);
            sun.intensity = 1f;
            sun.shadowStrength = 1f;
            sun.transform.rotation = Quaternion.Euler(50f, -30f, 0f);
            RenderSettings.sun = sun;
            Finish();
        }

        static void Finish()
        {
            DynamicGI.UpdateEnvironment();
            EditorSceneManager.MarkSceneDirty(EditorSceneManager.GetActiveScene());
            SceneView.RepaintAll();
        }

        /// <summary>The scene's Directional Light (created if missing).</summary>
        static Light MainLight()
        {
            if (RenderSettings.sun != null) return RenderSettings.sun;
            foreach (var l in Object.FindObjectsByType<Light>(FindObjectsSortMode.None))
                if (l.type == LightType.Directional) return l;
            var go = new GameObject("Moonlight");
            Undo.RegisterCreatedObjectUndo(go, "Create Light");
            var light = go.AddComponent<Light>();
            light.type = LightType.Directional;
            return light;
        }

        static Material NightSkyMaterial()
        {
            var m = AssetDatabase.LoadAssetAtPath<Material>(NightMatPath);
            if (m != null) return m;
            var sh = Shader.Find("DeltaAux/NightSky");
            if (sh == null) return null;
            m = new Material(sh);
            m.SetVector("_MoonDir", MoonDir.normalized);
            AssetDatabase.CreateAsset(m, NightMatPath);
            return m;
        }
    }
}
