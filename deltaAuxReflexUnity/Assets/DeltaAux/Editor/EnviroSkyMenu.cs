using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

namespace DeltaAux.EditorTools
{
    /// <summary>
    /// Connects Enviro 3 (Sky and Weather) sky · clouds · fog · time · weather to the current scene (DeltaAux > Lighting > Enviro Sky).
    ///   1) adds the ENVIRO_URP define (Enviro in URP mode) → after recompiling, continues automatically from 2)
    ///   2) adds EnviroURPRenderFeature to the URP renderers in use
    ///   3) places the Enviro 3 prefab, camera = the scene's MainCamera (CockpitCamera)
    ///   4) disables existing Directional Lights (Enviro creates its own sun · moon lighting) — undo with Remove Enviro Sky
    /// Enviro is an external asset not in git → types are looked up by name (this code compiles without the asset).
    /// </summary>
    [InitializeOnLoad]
    public static class EnviroSkyMenu
    {
        const string PrefabPath = "Assets/Enviro 3 - Sky and Weather/Enviro 3.prefab";
        const string Define = "ENVIRO_URP";
        const string PendingKey = "DeltaAux.EnviroSkyPending";
        const string FeatureType = "Enviro.EnviroURPRenderFeature";
        const string ManagerType = "Enviro.EnviroManager";
        const string QualityDir = "Assets/Enviro 3 - Sky and Weather/Profiles/Quality";

        static EnviroSkyMenu()
        {
            if (SessionState.GetBool(PendingKey, false)) EditorApplication.delayCall += Continue;
        }

        static void Continue()
        {
            if (EditorApplication.isCompiling || EditorApplication.isUpdating) { EditorApplication.delayCall += Continue; return; }
            SessionState.SetBool(PendingKey, false);
            if (HasDefine()) Finish();
        }

        [MenuItem("DeltaAux/Lighting/Enviro Sky")]
        static void Setup()
        {
            if (EditorApplication.isPlaying) { EditorUtility.DisplayDialog("Enviro Sky", "Stop play mode first.", "OK"); return; }
            if (AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath) == null)
            {
                EditorUtility.DisplayDialog("Enviro Sky", $"{PrefabPath} not found. Import Enviro 3 - Sky and Weather.", "OK");
                return;
            }
            if (!HasDefine())
            {
                AddDefine();
                SessionState.SetBool(PendingKey, true);
                Debug.Log("[DeltaAux] Enviro: added the ENVIRO_URP define — setup continues automatically after recompiling.");
                return;
            }
            Finish();
        }

        [MenuItem("DeltaAux/Lighting/Remove Enviro Sky")]
        static void Remove()
        {
            if (EditorApplication.isPlaying) return;
            var mgr = FindManager();
            if (mgr != null) Undo.DestroyObjectImmediate(mgr.gameObject);
            foreach (var l in AllSceneLights())
                if (l.type == LightType.Directional && !l.gameObject.activeSelf && (l.name.StartsWith("Directional Light") || l.name == "Moonlight"))
                {
                    Undo.RecordObject(l.gameObject, "Remove Enviro Sky");
                    l.gameObject.SetActive(true);
                }
            SceneLightingMenu.Day();
            Debug.Log("[DeltaAux] Enviro removed — restored the default sky (Day). Save the scene.");
        }

        static void Finish()
        {
            var featureType = FindType(FeatureType);
            var managerType = FindType(ManagerType);
            if (featureType == null || managerType == null)
            {
                Debug.LogError("[DeltaAux] Enviro types not found (check the Console for compile errors).");
                return;
            }

            int added = AddRendererFeature(featureType);
            SetClouds(false);
            SetSound(false);

            var mgr = FindManager();
            if (mgr == null)
            {
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath);
                var go = (GameObject)PrefabUtility.InstantiatePrefab(prefab);
                go.name = "Enviro 3";
                Undo.RegisterCreatedObjectUndo(go, "Enviro Sky");
                mgr = go.GetComponent(managerType);
            }

            // camera: the scene camera tagged MainCamera (renders the scenery outside the cockpit)
            Camera cam = null;
            foreach (var c in UnityEngine.Object.FindObjectsByType<Camera>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                if (c.CompareTag("MainCamera") && c.targetTexture == null) { cam = c; break; }
            if (mgr != null && cam != null)
            {
                var so = new SerializedObject(mgr);
                var p = so.FindProperty("Camera");
                if (p != null) { p.objectReferenceValue = cam; so.ApplyModifiedProperties(); }
            }

            // disable existing sun · moon lights (keep only Enviro's)
            int off = 0;
            foreach (var l in AllSceneLights())
            {
                if (l.type != LightType.Directional || mgr != null && l.transform.IsChildOf(mgr.transform)) continue;
                if (!l.gameObject.activeSelf) continue;
                Undo.RecordObject(l.gameObject, "Enviro Sky");
                l.gameObject.SetActive(false);
                off++;
            }
            RenderSettings.fog = false;   // fog is handled by the Enviro Fog module

            if (mgr != null) Selection.activeObject = mgr.gameObject;
            EditorSceneManager.MarkSceneDirty(EditorSceneManager.GetActiveScene());
            Debug.Log($"[DeltaAux] Enviro Sky setup done — {added} renderer feature(s) added, camera {(cam != null ? cam.name : "none (auto via CameraTag=MainCamera)")}, " +
                      $"{off} existing Directional Light(s) disabled. Save the scene (Ctrl+S).");
        }

        [MenuItem("DeltaAux/Lighting/Enviro Sound Off")] static void SoundOff() => SetSound(false);
        [MenuItem("DeltaAux/Lighting/Enviro Sound On")] static void SoundOn() => SetSound(true);

        /// <summary>Enviro audio (ambience · weather · thunder) master volume 0/1 — the Audio module inside the scene Enviro's configuration asset.</summary>
        static void SetSound(bool on)
        {
            var mgr = FindManager();
            if (mgr == null) { Debug.LogWarning("[DeltaAux] No Enviro in the scene."); return; }
            var config = new SerializedObject(mgr).FindProperty("configuration")?.objectReferenceValue;
            var audio = config != null ? new SerializedObject(config).FindProperty("Audio")?.objectReferenceValue : null;
            if (audio == null) { Debug.Log("[DeltaAux] The Enviro configuration has no Audio module (already silent)."); return; }
            var so = new SerializedObject(audio);
            foreach (var name in new[] { "Settings.ambientMasterVolume", "Settings.weatherMasterVolume", "Settings.thunderMasterVolume" })
            {
                var p = so.FindProperty(name);
                if (p != null) p.floatValue = on ? 1f : 0f;
            }
            so.ApplyModifiedProperties();
            EditorUtility.SetDirty(audio);
            AssetDatabase.SaveAssets();
            Debug.Log($"[DeltaAux] Enviro sound {(on ? "on" : "off")}");
        }

        [MenuItem("DeltaAux/Lighting/Enviro Clouds Off")] static void CloudsOff() => SetClouds(false);
        [MenuItem("DeltaAux/Lighting/Enviro Clouds On")] static void CloudsOn() => SetClouds(true);

        /// <summary>Toggles clouds (volumetric · flat · cirrus) in every Enviro quality preset — the presets overwrite cloud settings every frame, so it is done there.</summary>
        static void SetClouds(bool on)
        {
            if (!AssetDatabase.IsValidFolder(QualityDir)) return;
            int n = 0;
            foreach (var guid in AssetDatabase.FindAssets("t:ScriptableObject", new[] { QualityDir }))
            {
                var asset = AssetDatabase.LoadAssetAtPath<ScriptableObject>(AssetDatabase.GUIDToAssetPath(guid));
                if (asset == null) continue;
                var so = new SerializedObject(asset);
                var vc = so.FindProperty("volumetricCloudsOverride.volumetricClouds");
                var fc = so.FindProperty("flatCloudsOverride.flatClouds");
                var cc = so.FindProperty("flatCloudsOverride.cirrusClouds");
                if (vc == null) continue;
                vc.boolValue = on;
                if (fc != null) fc.boolValue = on;
                if (cc != null) cc.boolValue = on;
                so.ApplyModifiedProperties();
                EditorUtility.SetDirty(asset);
                n++;
            }
            AssetDatabase.SaveAssets();
            Debug.Log($"[DeltaAux] Enviro clouds {(on ? "on" : "off")} — {n} quality preset(s)");
        }

        // ─────────────────────────────────────────────

        static int AddRendererFeature(Type featureType)
        {
            var assets = new HashSet<RenderPipelineAsset>();
            if (GraphicsSettings.defaultRenderPipeline != null) assets.Add(GraphicsSettings.defaultRenderPipeline);
            for (int i = 0; i < QualitySettings.count; i++)
            {
                var a = QualitySettings.GetRenderPipelineAssetAt(i);
                if (a != null) assets.Add(a);
            }
            int added = 0;
            foreach (var rp in assets)
            {
                var rpSo = new SerializedObject(rp);
                var list = rpSo.FindProperty("m_RendererDataList");
                if (list == null) continue;
                for (int i = 0; i < list.arraySize; i++)
                {
                    var data = list.GetArrayElementAtIndex(i).objectReferenceValue as ScriptableObject;
                    if (data == null) continue;
                    var so = new SerializedObject(data);
                    var feats = so.FindProperty("m_RendererFeatures");
                    var map = so.FindProperty("m_RendererFeatureMap");
                    if (feats == null || map == null) continue;
                    bool has = false;
                    for (int f = 0; f < feats.arraySize; f++)
                        if (feats.GetArrayElementAtIndex(f).objectReferenceValue != null &&
                            featureType.IsInstanceOfType(feats.GetArrayElementAtIndex(f).objectReferenceValue)) has = true;
                    if (has) continue;

                    var feature = ScriptableObject.CreateInstance(featureType);
                    feature.name = "EnviroURPRenderFeature";
                    AssetDatabase.AddObjectToAsset(feature, data);
                    AssetDatabase.TryGetGUIDAndLocalFileIdentifier(feature, out _, out long localId);
                    feats.arraySize++;
                    feats.GetArrayElementAtIndex(feats.arraySize - 1).objectReferenceValue = feature;
                    map.arraySize++;
                    map.GetArrayElementAtIndex(map.arraySize - 1).longValue = localId;
                    so.ApplyModifiedProperties();
                    EditorUtility.SetDirty(data);
                    added++;
                }
            }
            if (added > 0) AssetDatabase.SaveAssets();
            return added;
        }

        static IEnumerable<Light> AllSceneLights() =>
            UnityEngine.Object.FindObjectsByType<Light>(FindObjectsInactive.Include, FindObjectsSortMode.None)
                .Where(l => l.gameObject.scene.IsValid());

        static Component FindManager()
        {
            var t = FindType(ManagerType);
            if (t == null) return null;
            return UnityEngine.Object.FindObjectsByType(t, FindObjectsInactive.Include, FindObjectsSortMode.None)
                .OfType<Component>().FirstOrDefault(c => c.gameObject.scene.IsValid());
        }

        static Type FindType(string name)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                var t = asm.GetType(name);
                if (t != null) return t;
            }
            return null;
        }

        static readonly NamedBuildTarget[] Targets = { NamedBuildTarget.Standalone, NamedBuildTarget.Android };

        static bool HasDefine() =>
            PlayerSettings.GetScriptingDefineSymbols(NamedBuildTarget.Standalone).Split(';').Contains(Define);

        static void AddDefine()
        {
            foreach (var t in Targets)
            {
                var list = PlayerSettings.GetScriptingDefineSymbols(t).Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries).ToList();
                if (list.Contains(Define)) continue;
                list.Add(Define);
                PlayerSettings.SetScriptingDefineSymbols(t, string.Join(";", list));
            }
        }
    }
}
