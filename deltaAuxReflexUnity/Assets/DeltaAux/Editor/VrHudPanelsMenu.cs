using DeltaAux.Hud;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace DeltaAux.EditorTools
{
    /// <summary>
    /// Menu that builds the all-around monitor UI as scene objects (Undo supported). Afterwards, adjust position · size · color with the mouse in the Scene view.
    ///
    ///   Tools > Create VR HUD + Lap Console
    ///     Creates a 360° monitor (PanoramicMonitor, if missing) and VR HUD Panels (central HUD + lap console) under CockpitRig.
    ///     · central HUD: same dimensions as the Godot central HUD (1 unit = Godot 1 px, 1920 × 1080 = 80° vertical)
    ///     · 6-way lap console: brainwave · AI/FBW · main console · (below) 4 km 3D spherical hologram map + RWR · radar · weapons — layout in the Lap Console's LapConsole Inspector
    ///   Tools > Rebuild Lap Console
    ///     Keeps the central HUD of the existing VR HUD Panels and only replaces the lower instruments (old Left · Center · Right Panel or Lap Console) with the new lap console.
    ///   Tools > Add Monitor UI Canvas
    ///     One more empty canvas on the monitor (in the direction the Scene view camera looks). Put Images · Texts inside and decorate freely.
    ///
    ///   Tools > Monitor UI > Flat Preview
    ///     Temporarily shows the sphere-bent UI flat (for clicking edge elements). Press again to return to the sphere.
    ///
    /// MonitorUiCanvas attaches canvases to the monitor sphere and the MonitorUI shader (Materials/MonitorUI.mat) bends the content onto it.
    /// Dragging with the move tool slides along the sphere and always faces the pilot.
    /// Monitor look (vertical panel band · domes above/below · angle gauges (1 heading rail · 2 pitch tapes) · edge lines · color) is in Assets/DeltaAux/Materials/PanoramicMonitor.mat.
    /// Value hookup is done at runtime by CockpitPanels on VR HUD Panels. 360° target markers (AR) are drawn on the monitor at runtime.
    /// CockpitRig lookup order: CockpitRig among the selected object (or its parents) → the scene's CockpitDisplay.rig → an object named CockpitRig.
    /// </summary>
    public static class VrHudPanelsMenu
    {
        const string MonitorMatPath = "Assets/DeltaAux/Materials/PanoramicMonitor.mat";
        const string UiMatPath = "Assets/DeltaAux/Materials/MonitorUI.mat";
        const string HoloMatPath = "Assets/DeltaAux/Materials/HoloAdditive.mat";
        const string FlatMenu = "Tools/Monitor UI/Flat Preview";

        const string Title = "VR HUD + Lap Console";

        [MenuItem("Tools/Create VR HUD + Lap Console")]
        public static void Create()
        {
            if (!CheckNotPlaying()) return;
            var rig = FindRig();
            if (rig == null)
            {
                EditorUtility.DisplayDialog(Title, "CockpitRig not found. Select CockpitRig in the Hierarchy and run again.", "OK");
                return;
            }
            var existing = rig.GetComponentInChildren<CockpitPanels>(true);
            if (existing != null)
            {
                if (!EditorUtility.DisplayDialog(Title, $"'{existing.name}' already exists under {rig.name}. Delete it and create a new one? (Undo can revert it; the monitor is kept)", "Create new", "Cancel"))
                    return;
                Undo.DestroyObjectImmediate(existing.gameObject);
            }
            var panels = CreateUnder(rig);
            Selection.activeGameObject = panels.gameObject;
            EditorSceneManager.MarkSceneDirty(rig.gameObject.scene);
            Debug.Log($"[DeltaAux] Created {rig.name}/{CockpitPanelsFactory.RootName} — edit in the Scene view, then save the scene.");
        }

        /// <summary>Creates the monitor (if missing) + central HUD · lap console (also used by the scene builder). Registers Undo.</summary>
        public static CockpitPanels CreateUnder(Transform rig)
        {
            var display = rig.GetComponentInParent<CockpitDisplay>();
            Vector3 eye = display != null ? display.eyeOffset : Vector3.zero;
            bool hadMonitor = rig.GetComponentInChildren<PanoramicMonitor>(true) != null;
            var panels = CockpitPanelsFactory.Create(rig, eye, MonitorMaterial(), true, UiMaterial(), HoloMaterial());
            Undo.RegisterCreatedObjectUndo(panels.gameObject, "Create VR HUD + Lap Console");
            var monitor = rig.GetComponentInChildren<PanoramicMonitor>(true);
            if (monitor != null && !hadMonitor)
            {
                Undo.RegisterCreatedObjectUndo(monitor.gameObject, "Create Panoramic Monitor");
                // the sphere surrounds the cockpit, so keep clicks from hitting the monitor (UI · seat can be picked directly)
                SceneVisibilityManager.instance.DisablePicking(monitor.gameObject, true);
            }
            return panels;
        }

        /// <summary>Names of the old lower-row instruments (removed by Rebuild Lap Console).</summary>
        static readonly string[] OldPanels = { "Left Panel", "Center Panel", "Right Panel", CockpitPanelsFactory.LapRootName };

        [MenuItem("Tools/Rebuild Lap Console")]
        public static void RebuildLap()
        {
            if (!CheckNotPlaying()) return;
            var rig = FindRig();
            var panels = rig != null ? rig.GetComponentInChildren<CockpitPanels>(true) : null;
            if (panels == null)
            {
                EditorUtility.DisplayDialog(Title, "No VR HUD Panels (CockpitPanels). Run Tools > Create VR HUD + Lap Console first.", "OK");
                return;
            }
            var old = new System.Collections.Generic.List<GameObject>();
            foreach (Transform c in panels.transform)
                if (System.Array.IndexOf(OldPanels, c.name) >= 0) old.Add(c.gameObject);
            string names = old.Count > 0 ? string.Join(", ", old.ConvertAll(o => o.name)) : "(none)";
            if (!EditorUtility.DisplayDialog(Title, $"Removes {names} under {panels.name} and creates a new 6-way lap console. The central HUD is kept. (Undo supported)", "Rebuild", "Cancel"))
                return;
            Undo.SetCurrentGroupName("Rebuild Lap Console");
            int group = Undo.GetCurrentGroup();
            Undo.RecordObject(panels, "Rebuild Lap Console");
            var keep = new System.Collections.Generic.List<Canvas>();
            foreach (var cv in panels.canvases)
                if (cv != null && !old.Exists(o => cv.transform.IsChildOf(o.transform))) keep.Add(cv);
            foreach (var o in old) Undo.DestroyObjectImmediate(o);
            var lap = CockpitPanelsFactory.BuildLapConsole(panels, HoloMaterial());
            Undo.RegisterCreatedObjectUndo(lap.gameObject, "Rebuild Lap Console");
            keep.AddRange(CockpitPanelsFactory.LapCanvases(lap));
            panels.canvases = keep.ToArray();
            EditorUtility.SetDirty(panels);
            Undo.CollapseUndoOperations(group);
            Selection.activeGameObject = lap.gameObject;
            EditorSceneManager.MarkSceneDirty(panels.gameObject.scene);
            Debug.Log($"[DeltaAux] Created {panels.name}/{CockpitPanelsFactory.LapRootName} — adjust via the LapConsole Inspector (LapOffset · TiltAngle · CurveRadius · PanelSpacing), then save the scene.");
        }

        /// <summary>
        /// Updates an existing scene's central HUD: creates the Vulcan heat · rifle ammo vertical gauges below the crosshair and the ground arrow beside the altimeter (removes the old roll ring ground indicator),
        /// and removes the short-lived horizontal remaining bars (now beside the HMD gaze reticle) · the removed laser gauge. Safe to run repeatedly; everything else is unchanged.
        /// </summary>
        [MenuItem("Tools/Update Center HUD")]
        public static void RestoreCenterGauges()
        {
            if (!CheckNotPlaying()) return;
            var rig = FindRig();
            var panels = rig != null ? rig.GetComponentInChildren<CockpitPanels>(true) : null;
            var cross = panels != null && panels.centerCanvas != null ? panels.centerCanvas.transform.Find("Crosshair") as RectTransform : null;
            if (cross == null)
            {
                EditorUtility.DisplayDialog(Title, "No central HUD (CockpitPanels.centerCanvas/Crosshair). Run Tools > Create VR HUD + Lap Console first.", "OK");
                return;
            }
            Undo.SetCurrentGroupName("Restore Center HUD Gauges");
            int group = Undo.GetCurrentGroup();
            Undo.RecordObject(panels, "Restore Center HUD Gauges");
            var old = new System.Collections.Generic.List<GameObject>();
            foreach (Transform c in cross)
                if (System.Array.IndexOf(CockpitPanelsFactory.CenterWeaponGaugeNames, c.name) >= 0
                    || System.Array.IndexOf(CockpitPanelsFactory.RemovedCrosshairNames, c.name) >= 0) old.Add(c.gameObject);
            var cv = (RectTransform)panels.centerCanvas.transform;
            var down = cv.Find(CockpitPanelsFactory.DownMarkerName);   // old roll ring ground indicator → replaced by the arrow beside the altimeter
            if (down != null) old.Add(down.gameObject);
            foreach (var n in CockpitPanelsFactory.RemovedCenterNames)   // removed tunnel vision gauge
            {
                var t = cv.Find(n);
                if (t != null) old.Add(t.gameObject);
            }
            var arrow = cross.Find(CockpitPanelsFactory.AltDownArrowName);
            if (arrow != null) old.Add(arrow.gameObject);
            foreach (var o in old) Undo.DestroyObjectImmediate(o);
            foreach (var go in CockpitPanelsFactory.BuildWeaponGauges(cross, panels, CockpitPanelsFactory.CrosshairUnit))
                Undo.RegisterCreatedObjectUndo(go, "Restore Center HUD Gauges");
            var marker = CockpitPanelsFactory.BuildAltDownArrow(cross, panels, CockpitPanelsFactory.CrosshairUnit);
            Undo.RegisterCreatedObjectUndo(marker, "Restore Center HUD Gauges");
            EditorUtility.SetDirty(panels);
            Undo.CollapseUndoOperations(group);
            EditorSceneManager.MarkSceneDirty(panels.gameObject.scene);
            Debug.Log($"[DeltaAux] Central HUD updated — vertical weapon gauges · ground arrow beside the altimeter ({old.Count} old item(s) replaced). Save the scene.");
        }

        [MenuItem("Tools/Add Monitor UI Canvas")]
        public static void AddCanvas()
        {
            if (!CheckNotPlaying()) return;
            var rig = FindRig();
            var root = rig != null ? rig.GetComponentInChildren<CockpitPanels>(true) : null;
            if (root == null)
            {
                EditorUtility.DisplayDialog("Monitor UI Canvas", "Create the monitor UI root first with Tools > Create VR HUD + Lap Console.", "OK");
                return;
            }
            // place it in the direction the Scene view camera looks (otherwise 30° up)
            float yaw = 0f, pitch = 30f;
            var sv = SceneView.lastActiveSceneView;
            if (sv != null)
            {
                Vector3 d = root.transform.InverseTransformDirection(sv.camera.transform.forward);
                yaw = Mathf.Atan2(d.x, d.z) * Mathf.Rad2Deg;
                pitch = Mathf.Clamp(Mathf.Asin(Mathf.Clamp(d.y, -1f, 1f)) * Mathf.Rad2Deg, -80f, 80f);
            }
            var cv = CockpitPanelsFactory.AddCanvas(root.transform, "Monitor UI Canvas", yaw, pitch, new Vector2(1000f, 600f),
                CockpitPanelsFactory.PanelScale, true, UiMaterial());
            Undo.RegisterCreatedObjectUndo(cv.gameObject, "Add Monitor UI Canvas");
            Selection.activeGameObject = cv.gameObject;
            EditorSceneManager.MarkSceneDirty(root.gameObject.scene);
        }

        [MenuItem(FlatMenu)]
        static void ToggleFlat()
        {
            bool flat = Shader.GetGlobalFloat(MonitorUiCanvas.FlatId) < 0.5f;
            Shader.SetGlobalFloat(MonitorUiCanvas.FlatId, flat ? 1f : 0f);
            SceneView.RepaintAll();
        }

        [MenuItem(FlatMenu, true)]
        static bool ToggleFlatCheck()
        {
            Menu.SetChecked(FlatMenu, Shader.GetGlobalFloat(MonitorUiCanvas.FlatId) >= 0.5f);
            return true;
        }

        static Material MonitorMaterial() => LoadOrCreate(MonitorMatPath, PanoramicMonitor.ShaderName);

        static Material UiMaterial() => LoadOrCreate(UiMatPath, MonitorUiCanvas.ShaderName);

        /// <summary>3D hologram additive material (must be an asset so the shader is included in builds).</summary>
        static Material HoloMaterial() => LoadOrCreate(HoloMatPath, HoloTacticalMap.ShaderName);

        static Material LoadOrCreate(string path, string shader)
        {
            var m = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (m != null) return m;
            var sh = Shader.Find(shader);
            if (sh == null) return null;
            System.IO.Directory.CreateDirectory("Assets/DeltaAux/Materials");
            m = new Material(sh);
            AssetDatabase.CreateAsset(m, path);
            return m;
        }

        static bool CheckNotPlaying()
        {
            if (!EditorApplication.isPlaying) return true;
            EditorUtility.DisplayDialog("Monitor UI", "Changes in play mode are not saved to the scene. Stop play mode first.", "OK");
            return false;
        }

        static Transform FindRig()
        {
            for (var t = Selection.activeTransform; t != null; t = t.parent)
                if (t.name == "CockpitRig") return t;
            var display = Object.FindFirstObjectByType<CockpitDisplay>();
            if (display != null && display.rig != null) return display.rig;
            var go = GameObject.Find("CockpitRig");
            return go != null ? go.transform : null;
        }
    }
}
