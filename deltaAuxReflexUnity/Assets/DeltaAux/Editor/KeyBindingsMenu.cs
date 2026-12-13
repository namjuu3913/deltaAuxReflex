using System.IO;
using DeltaAux.Input;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace DeltaAux.EditorTools
{
    /// <summary>Open keybindings.json · reset to defaults (project folder, or next to the executable in builds).</summary>
    public static class KeyBindingsMenu
    {
        [MenuItem("DeltaAux/Input/Open Key Bindings (keybindings.json)")]
        static void Open()
        {
            KeyBindings.Load();   // creates it with defaults if missing · appends new actions
            EditorUtility.OpenWithDefaultApp(KeyBindings.FilePath);
        }

        [MenuItem("DeltaAux/Input/Add Rebind UI to Scene")]
        static void AddRebindUi()
        {
            if (EditorApplication.isPlaying) { EditorUtility.DisplayDialog("HOSAS", "Stop play mode first.", "OK"); return; }
            var existing = Object.FindFirstObjectByType<HosasRebindMenu>(FindObjectsInactive.Include);
            if (existing != null)
            {
                Selection.activeObject = existing;
                Debug.Log("[DeltaAux] HOSAS Rebind Menu is already in the scene (F1).");
                return;
            }
            var go = new GameObject("HOSAS Rebind Menu");
            Undo.RegisterCreatedObjectUndo(go, "Add Rebind UI");
            var m = go.AddComponent<HosasRebindMenu>();
            m.input = Object.FindFirstObjectByType<PilotInput>(FindObjectsInactive.Include);
            EditorSceneManager.MarkSceneDirty(go.scene);
            Selection.activeObject = go;
            Debug.Log("[DeltaAux] HOSAS Rebind Menu added — open/close with F1 during play. Save the scene (Ctrl+S).");
        }

        [MenuItem("DeltaAux/Input/Open HOSAS Bindings (hosas_bindings.json)")]
        static void OpenHosas()
        {
            string p = Path.Combine(Application.persistentDataPath, HosasBindings.FileName);
            if (File.Exists(p)) EditorUtility.RevealInFinder(p);
            else EditorUtility.DisplayDialog("HOSAS", $"No saved file yet (created when you change bindings in the in-game F1 menu):\n{p}", "OK");
        }

        [MenuItem("DeltaAux/Input/Reset Key Bindings To Default")]
        static void Reset()
        {
            if (!EditorUtility.DisplayDialog("Key Bindings", $"Overwrite {KeyBindings.FilePath} with the default layout?", "Overwrite", "Cancel")) return;
            KeyBindings.WriteDefaults();
        }
    }
}
