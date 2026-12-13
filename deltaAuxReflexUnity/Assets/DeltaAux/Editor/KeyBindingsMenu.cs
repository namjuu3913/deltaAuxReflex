using System.IO;
using DeltaAux.Input;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace DeltaAux.EditorTools
{
    /// <summary>keybindings.json 열기 · 기본값으로 되돌리기 (프로젝트 폴더, 빌드면 실행 파일 옆).</summary>
    public static class KeyBindingsMenu
    {
        [MenuItem("DeltaAux/Input/Open Key Bindings (keybindings.json)")]
        static void Open()
        {
            KeyBindings.Load();   // 없으면 기본값으로 만듦 · 새 동작 덧붙임
            EditorUtility.OpenWithDefaultApp(KeyBindings.FilePath);
        }

        [MenuItem("DeltaAux/Input/Add Rebind UI to Scene")]
        static void AddRebindUi()
        {
            if (EditorApplication.isPlaying) { EditorUtility.DisplayDialog("HOSAS", "플레이를 멈춘 뒤 실행하세요.", "확인"); return; }
            var existing = Object.FindFirstObjectByType<HosasRebindMenu>(FindObjectsInactive.Include);
            if (existing != null)
            {
                Selection.activeObject = existing;
                Debug.Log("[DeltaAux] HOSAS Rebind Menu가 이미 씬에 있습니다 (F1).");
                return;
            }
            var go = new GameObject("HOSAS Rebind Menu");
            Undo.RegisterCreatedObjectUndo(go, "Add Rebind UI");
            var m = go.AddComponent<HosasRebindMenu>();
            m.input = Object.FindFirstObjectByType<PilotInput>(FindObjectsInactive.Include);
            EditorSceneManager.MarkSceneDirty(go.scene);
            Selection.activeObject = go;
            Debug.Log("[DeltaAux] HOSAS Rebind Menu 추가 — 플레이 중 F1로 열기/닫기. 씬을 저장하세요 (Ctrl+S).");
        }

        [MenuItem("DeltaAux/Input/Open HOSAS Bindings (hosas_bindings.json)")]
        static void OpenHosas()
        {
            string p = Path.Combine(Application.persistentDataPath, HosasBindings.FileName);
            if (File.Exists(p)) EditorUtility.RevealInFinder(p);
            else EditorUtility.DisplayDialog("HOSAS", $"아직 저장된 파일이 없습니다 (게임 안 F1 메뉴에서 바꾸면 생김):\n{p}", "확인");
        }

        [MenuItem("DeltaAux/Input/Reset Key Bindings To Default")]
        static void Reset()
        {
            if (!EditorUtility.DisplayDialog("Key Bindings", $"{KeyBindings.FilePath}를 기본 배치로 덮어쓸까요?", "덮어쓰기", "취소")) return;
            KeyBindings.WriteDefaults();
        }
    }
}
