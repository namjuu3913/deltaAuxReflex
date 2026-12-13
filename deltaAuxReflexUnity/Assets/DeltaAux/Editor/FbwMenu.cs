using DeltaAux.Flight;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace DeltaAux.EditorTools
{
    /// <summary>DeltaAux > Flight — attaches the flight-mode FBW to the PlayerShip in the current scene and creates a tuning asset.</summary>
    public static class FbwMenu
    {
        const string TuningPath = "Assets/DeltaAux/FbwTuning.asset";

        [MenuItem("DeltaAux/Flight/Add FBW Mode Controller to Player")]
        static void AddController()
        {
            if (EditorApplication.isPlaying) { EditorUtility.DisplayDialog("FBW", "Stop play mode first.", "OK"); return; }
            var ship = Object.FindFirstObjectByType<ShipFlight>(FindObjectsInactive.Include);
            if (ship == null) { EditorUtility.DisplayDialog("FBW", "No ShipFlight (PlayerShip) in the scene.", "OK"); return; }
            var c = ship.GetComponent<FbwModeController>();
            if (c == null) c = Undo.AddComponent<FbwModeController>(ship.gameObject);
            Undo.RecordObject(ship, "FBW Modes");
            ship.modes = c;
            EditorUtility.SetDirty(ship);
            EditorSceneManager.MarkSceneDirty(ship.gameObject.scene);
            Selection.activeObject = c;
            Debug.Log($"[DeltaAux] FbwModeController on {ship.name} — set mode · layer · weights in the Inspector (live during play). Save the scene (Ctrl+S).");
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
            Debug.Log($"[DeltaAux] {TuningPath} — when assigned to the controller, this asset's values are used instead of the component's (values changed during play are kept).");
        }
    }
}
