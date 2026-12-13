using DeltaAux.Flight;
using DeltaAux.Hud;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace DeltaAux.EditorTools
{
    /// <summary>DeltaAux > UI — attaches the virtual control stick and the vertical FBW selector menu to the player in the current scene in one go (meshes · canvas are created at runtime).</summary>
    public static class CockpitUiMenu
    {
        [MenuItem("DeltaAux/UI/Add Virtual Joysticks & FBW Selector to Player")]
        static void Add()
        {
            if (EditorApplication.isPlaying) { EditorUtility.DisplayDialog("Cockpit UI", "Stop play mode first.", "OK"); return; }
            var ship = Object.FindFirstObjectByType<ShipFlight>(FindObjectsInactive.Include);
            if (ship == null) { EditorUtility.DisplayDialog("Cockpit UI", "No ShipFlight (PlayerShip) in the scene.", "OK"); return; }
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
                Debug.LogWarning("[DeltaAux] The player has no FbwModeController, so the FBW selector menu cannot change modes — DeltaAux > Flight > Add FBW Mode Controller to Player.");
            EditorUtility.SetDirty(sticks);
            EditorUtility.SetDirty(menu);
            EditorSceneManager.MarkSceneDirty(go.scene);
            Selection.activeObject = menu;
            Debug.Log($"[DeltaAux] {go.name}: virtual control stick + vertical FBW selector menu — uses the seat stick (GripBase/Grip/GripHat L·R) if present, otherwise primitives. " +
                      "During play: left-hand button 3 / Tab = menu, hat / arrow keys = select. Save the scene (Ctrl+S).");
        }
    }
}
