using DeltaAux.Flight;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace DeltaAux.EditorTools
{
    /// <summary>DeltaAux > Flight — 지금 씬의 PlayerShip에 기동 모드 FBW를 붙이고 튜닝 에셋을 만듦.</summary>
    public static class FbwMenu
    {
        const string TuningPath = "Assets/DeltaAux/FbwTuning.asset";

        [MenuItem("DeltaAux/Flight/Add FBW Mode Controller to Player")]
        static void AddController()
        {
            if (EditorApplication.isPlaying) { EditorUtility.DisplayDialog("FBW", "플레이를 멈춘 뒤 실행하세요.", "확인"); return; }
            var ship = Object.FindFirstObjectByType<ShipFlight>(FindObjectsInactive.Include);
            if (ship == null) { EditorUtility.DisplayDialog("FBW", "씬에 ShipFlight(PlayerShip)가 없습니다.", "확인"); return; }
            var c = ship.GetComponent<FbwModeController>();
            if (c == null) c = Undo.AddComponent<FbwModeController>(ship.gameObject);
            Undo.RecordObject(ship, "FBW Modes");
            ship.modes = c;
            EditorUtility.SetDirty(ship);
            EditorSceneManager.MarkSceneDirty(ship.gameObject.scene);
            Selection.activeObject = c;
            Debug.Log($"[DeltaAux] {ship.name}에 FbwModeController — 모드 · 레이어 · 가중치는 인스펙터에서 (플레이 중 실시간). 씬을 저장하세요 (Ctrl+S).");
        }

        [MenuItem("DeltaAux/Flight/Create FBW Tuning Asset")]
        static void CreateTuning()
        {
            var t = AssetDatabase.LoadAssetAtPath<FbwTuning>(TuningPath);
            if (t == null)
            {
                t = ScriptableObject.CreateInstance<FbwTuning>();
                AssetDatabase.CreateAsset(t, TuningPath);
                AssetDatabase.SaveAssets();
            }
            var c = Object.FindFirstObjectByType<FbwModeController>(FindObjectsInactive.Include);
            if (c != null && c.tuningAsset == null)
            {
                Undo.RecordObject(c, "FBW Tuning");
                c.tuningAsset = t;
                EditorUtility.SetDirty(c);
                EditorSceneManager.MarkSceneDirty(c.gameObject.scene);
            }
            Selection.activeObject = t;
            Debug.Log($"[DeltaAux] {TuningPath} — 컨트롤러에 지정하면 컴포넌트 값 대신 이 에셋 값을 씀 (플레이 중 바꾼 값이 남음).");
        }
    }
}
