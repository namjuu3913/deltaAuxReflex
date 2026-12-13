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
    /// Enviro 3 (Sky and Weather) 하늘 · 구름 · 안개 · 시간 · 날씨를 지금 씬에 연결 (DeltaAux > Lighting > Enviro Sky).
    ///   1) ENVIRO_URP 정의 추가 (Enviro를 URP 모드로) → 재컴파일 뒤 자동으로 2)부터 이어감
    ///   2) 사용 중인 URP 렌더러에 EnviroURPRenderFeature 추가
    ///   3) Enviro 3 프리팹 배치, 카메라 = 씬의 MainCamera (CockpitCamera)
    ///   4) 기존 Directional Light는 끔 (Enviro가 해 · 달 조명을 직접 만듦) — Remove Enviro Sky로 되돌림
    /// Enviro는 git에 없는 외부 에셋 → 타입을 이름으로 찾음 (에셋이 없어도 이 코드는 컴파일됨).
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
            if (EditorApplication.isPlaying) { EditorUtility.DisplayDialog("Enviro Sky", "플레이를 멈춘 뒤 실행하세요.", "확인"); return; }
            if (AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath) == null)
            {
                EditorUtility.DisplayDialog("Enviro Sky", $"{PrefabPath}이 없습니다. Enviro 3 - Sky and Weather를 임포트하세요.", "확인");
                return;
            }
            if (!HasDefine())
            {
                AddDefine();
                SessionState.SetBool(PendingKey, true);
                Debug.Log("[DeltaAux] Enviro: ENVIRO_URP 정의 추가 — 재컴파일 뒤 자동으로 이어서 설정합니다.");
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
            Debug.Log("[DeltaAux] Enviro 제거 — 기본 하늘(Day)로 되돌림. 씬을 저장하세요.");
        }

        static void Finish()
        {
            var featureType = FindType(FeatureType);
            var managerType = FindType(ManagerType);
            if (featureType == null || managerType == null)
            {
                Debug.LogError("[DeltaAux] Enviro 타입을 찾지 못함 (컴파일 오류가 있는지 Console 확인).");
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

            // 카메라: 씬의 MainCamera 태그 카메라 (콕핏 바깥 풍경을 그리는 카메라)
            Camera cam = null;
            foreach (var c in UnityEngine.Object.FindObjectsByType<Camera>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                if (c.CompareTag("MainCamera") && c.targetTexture == null) { cam = c; break; }
            if (mgr != null && cam != null)
            {
                var so = new SerializedObject(mgr);
                var p = so.FindProperty("Camera");
                if (p != null) { p.objectReferenceValue = cam; so.ApplyModifiedProperties(); }
            }

            // 기존 해 · 달 조명 끔 (Enviro 것만 남김)
            int off = 0;
            foreach (var l in AllSceneLights())
            {
                if (l.type != LightType.Directional || mgr != null && l.transform.IsChildOf(mgr.transform)) continue;
                if (!l.gameObject.activeSelf) continue;
                Undo.RecordObject(l.gameObject, "Enviro Sky");
                l.gameObject.SetActive(false);
                off++;
            }
            RenderSettings.fog = false;   // 안개는 Enviro Fog 모듈이

            if (mgr != null) Selection.activeObject = mgr.gameObject;
            EditorSceneManager.MarkSceneDirty(EditorSceneManager.GetActiveScene());
            Debug.Log($"[DeltaAux] Enviro Sky 설정 완료 — 렌더러 기능 {added}개 추가, 카메라 {(cam != null ? cam.name : "없음 (CameraTag=MainCamera로 자동)")}, " +
                      $"기존 Directional Light {off}개 끔. 씬을 저장하세요 (Ctrl+S).");
        }

        [MenuItem("DeltaAux/Lighting/Enviro Sound Off")] static void SoundOff() => SetSound(false);
        [MenuItem("DeltaAux/Lighting/Enviro Sound On")] static void SoundOn() => SetSound(true);

        /// <summary>Enviro 오디오 (환경음 · 날씨 · 천둥) 마스터 볼륨 0/1 — 씬 Enviro의 구성(configuration) 에셋 안 Audio 모듈.</summary>
        static void SetSound(bool on)
        {
            var mgr = FindManager();
            if (mgr == null) { Debug.LogWarning("[DeltaAux] 씬에 Enviro가 없습니다."); return; }
            var config = new SerializedObject(mgr).FindProperty("configuration")?.objectReferenceValue;
            var audio = config != null ? new SerializedObject(config).FindProperty("Audio")?.objectReferenceValue : null;
            if (audio == null) { Debug.Log("[DeltaAux] Enviro 구성에 Audio 모듈이 없습니다 (이미 소리 없음)."); return; }
            var so = new SerializedObject(audio);
            foreach (var name in new[] { "Settings.ambientMasterVolume", "Settings.weatherMasterVolume", "Settings.thunderMasterVolume" })
            {
                var p = so.FindProperty(name);
                if (p != null) p.floatValue = on ? 1f : 0f;
            }
            so.ApplyModifiedProperties();
            EditorUtility.SetDirty(audio);
            AssetDatabase.SaveAssets();
            Debug.Log($"[DeltaAux] Enviro 소리 {(on ? "켬" : "끔")}");
        }

        [MenuItem("DeltaAux/Lighting/Enviro Clouds Off")] static void CloudsOff() => SetClouds(false);
        [MenuItem("DeltaAux/Lighting/Enviro Clouds On")] static void CloudsOn() => SetClouds(true);

        /// <summary>Enviro 품질 프리셋 전부에서 구름(입체 · 평면 · 권운) 켜기/끄기 — 품질 프리셋이 매 프레임 구름 설정을 덮어쓰므로 거기서.</summary>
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
            Debug.Log($"[DeltaAux] Enviro 구름 {(on ? "켬" : "끔")} — 품질 프리셋 {n}개");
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
