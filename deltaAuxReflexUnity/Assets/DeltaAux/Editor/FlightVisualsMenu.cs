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
    /// 비행용 화면 개선 (DeltaAux > Lighting > Flight Visuals). 지금 씬 + 사용 중인 URP 설정에 적용 · 씬 저장 필요.
    ///   · 포스트 프로세싱: MainCamera에서 켜고 전역 Volume(Assets/DeltaAux/Settings/FlightPost.asset)
    ///       ACES 톤매핑 (HDR 하늘 · 해가 하얗게 날아가지 않게) + 약한 블룸 + 대비 · 채도 조금
    ///       VR 멀미 요소(비네트 · 모션 블러 · 색수차 · 렌즈 왜곡 · 피사계 심도)는 넣지 않음
    ///   · 그림자: 거리 50 m → 2.5 km, 4단계 캐스케이드 (협곡 벽 · 바위 그림자가 비행 고도에서 보이게)
    ///   · 지형도 그림자를 드리움 (TerrainPerformance)
    /// Enviro가 있으면 구름 끄기는 DeltaAux > Lighting > Enviro Clouds Off.
    /// </summary>
    public static class FlightVisualsMenu
    {
        const string ProfileDir = "Assets/DeltaAux/Settings";
        const string ProfilePath = ProfileDir + "/FlightPost.asset";
        const string VolumeName = "Flight Post Volume";

        [MenuItem("DeltaAux/Lighting/Flight Visuals")]
        static void Apply()
        {
            if (EditorApplication.isPlaying) { EditorUtility.DisplayDialog("Flight Visuals", "플레이를 멈춘 뒤 실행하세요.", "확인"); return; }

            var profile = Profile();

            // 전역 Volume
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

            // 바깥 풍경 카메라에 포스트 프로세싱
            int cams = 0;
            foreach (var c in Object.FindObjectsByType<Camera>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                if (!c.CompareTag("MainCamera") || c.targetTexture != null) continue;
                var data = c.GetUniversalAdditionalCameraData();
                Undo.RecordObject(data, "Flight Visuals");
                data.renderPostProcessing = true;
                data.antialiasing = AntialiasingMode.None;   // VR은 MSAA 쪽이 선명 (SMAA · FXAA는 흐림)
                Undo.RecordObject(c, "Flight Visuals");
                c.allowHDR = true;
                EditorUtility.SetDirty(data);
                cams++;
            }

            int rp = ApplyShadows();

            // 지형 그림자
            foreach (var tp in Object.FindObjectsByType<TerrainPerformance>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                Undo.RecordObject(tp, "Flight Visuals");
                tp.Apply();
                EditorUtility.SetDirty(tp);
            }

            EditorSceneManager.MarkSceneDirty(EditorSceneManager.GetActiveScene());
            Selection.activeObject = profile;
            Debug.Log($"[DeltaAux] Flight Visuals — 포스트 프로세싱 카메라 {cams}개, 그림자 설정 {rp}개 URP 에셋. " +
                      $"Volume 값은 {ProfilePath}에서 조절. 씬을 저장하세요 (Ctrl+S).");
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

            var smh = Add<ShadowsMidtonesHighlights>(profile);   // 그림자 쪽을 약간 푸르게 → 입체감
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

        /// <summary>사용 중인 URP 에셋들 그림자: 비행 거리용.</summary>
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
                // 가까운 쪽에 해상도를 몰아줌: 0~50 m · 50~250 m · 250~900 m · 900~2500 m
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
