using DeltaAux.Flight;
using DeltaAux.Hud;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace DeltaAux.EditorTools
{
    /// <summary>DeltaAux > UI — 지금 씬의 플레이어에 가상 조종간 · FBW 수직 선택 메뉴를 한 번에 붙임 (메시 · 캔버스는 실행 때 자동 생성).</summary>
    public static class CockpitUiMenu
    {
        [MenuItem("DeltaAux/UI/Add Virtual Joysticks & FBW Selector to Player")]
        static void Add()
        {
            if (EditorApplication.isPlaying) { EditorUtility.DisplayDialog("Cockpit UI", "플레이를 멈춘 뒤 실행하세요.", "확인"); return; }
            var ship = Object.FindFirstObjectByType<ShipFlight>(FindObjectsInactive.Include);
            if (ship == null) { EditorUtility.DisplayDialog("Cockpit UI", "씬에 ShipFlight(PlayerShip)가 없습니다.", "확인"); return; }
            var go = ship.gameObject;
            var sticks = go.GetComponent<VirtualJoystickAnimator>();
            if (sticks == null) sticks = Undo.AddComponent<VirtualJoystickAnimator>(go);
            Undo.RecordObject(sticks, "Virtual Joysticks");
            if (sticks.cockpitRoot == null)
            {
                var rig = go.transform.Find("CockpitRig");
                if (rig != null) sticks.cockpitRoot = rig;
            }
            var menu = go.GetComponent<CockpitFbwSelector>();
            if (menu == null) menu = Undo.AddComponent<CockpitFbwSelector>(go);
            Undo.RecordObject(menu, "FBW Selector");
            menu.sticks = sticks;
            if (go.GetComponent<FbwModeController>() == null)
                Debug.LogWarning("[DeltaAux] 플레이어에 FbwModeController가 없어 FBW 선택 메뉴가 모드를 바꿀 수 없습니다 — DeltaAux > Flight > Add FBW Mode Controller to Player.");
            EditorUtility.SetDirty(sticks);
            EditorUtility.SetDirty(menu);
            EditorSceneManager.MarkSceneDirty(go.scene);
            Selection.activeObject = menu;
            Debug.Log($"[DeltaAux] {go.name}: 가상 조종간 + FBW 수직 선택 메뉴 — 좌석 조종간(GripBase/Grip/GripHat L·R)이 있으면 그것을, 없으면 프리미티브를 씀. " +
                      "플레이 중 왼손 버튼 3 / Tab = 메뉴, 햇 / 방향키 = 선택. 씬을 저장하세요 (Ctrl+S).");
        }
    }
}
