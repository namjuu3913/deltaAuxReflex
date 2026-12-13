using DeltaAux.Hud;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace DeltaAux.EditorTools
{
    /// <summary>
    /// 전방위 모니터 UI를 씬 오브젝트로 만드는 메뉴 (Undo 가능). 만든 뒤 Scene 뷰에서 마우스로 위치 · 크기 · 색을 고치면 된다.
    ///
    ///   Tools > Create VR HUD + Lap Console
    ///     CockpitRig 아래에 360° 모니터(PanoramicMonitor, 없으면)와 VR HUD Panels(중앙 HUD + 무릎 위 랩 콘솔)를 만든다.
    ///     · 중앙 HUD: Godot 중앙 HUD와 같은 치수 (1 단위 = Godot 1 px, 1920 × 1080 = 세로 80°)
    ///     · 랩 콘솔 6분할: 뇌파 · AI/FBW · 메인 콘솔 · (아래) 4 km 3D 구형 홀로그램 맵 + RWR · 레이더 · 무장 — 배치는 Lap Console의 LapConsole 인스펙터
    ///   Tools > Rebuild Lap Console
    ///     기존 VR HUD Panels의 중앙 HUD는 그대로 두고 아래 계기판(옛 Left · Center · Right Panel 또는 Lap Console)만 새 랩 콘솔로 바꾼다.
    ///   Tools > Add Monitor UI Canvas
    ///     모니터 위에 빈 캔버스를 하나 더 (Scene 뷰 카메라가 보는 방향). 그 안에 Image · Text를 넣어 자유롭게 꾸밈.
    ///
    ///   Tools > Monitor UI > Flat Preview
    ///     구면으로 휜 UI를 잠시 평면으로 (가장자리 요소를 클릭해 고를 때). 다시 누르면 구면.
    ///
    /// 캔버스는 MonitorUiCanvas가 모니터 구면에 붙이고 MonitorUI 셰이더(Materials/MonitorUI.mat)가 내용을 구면으로 휜다.
    /// 이동 도구로 끌면 구면을 따라 미끄러지고 항상 조종사를 향한다.
    /// 모니터 모양(세로 패널 띠 · 위아래 돔 · 각도계(헤딩 레일 1줄 · 피치 테이프 2줄) · 경계 선 · 색)은 Assets/DeltaAux/Materials/PanoramicMonitor.mat에서.
    /// 값 연결은 VR HUD Panels의 CockpitPanels가 실행 중에 한다. 360° 표적 마커(AR)는 실행 중에 모니터에 그려진다.
    /// CockpitRig 찾는 순서: 선택한 오브젝트(또는 그 부모) 중 CockpitRig → 씬의 CockpitDisplay.rig → 이름이 CockpitRig인 오브젝트.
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
                EditorUtility.DisplayDialog(Title, "CockpitRig를 찾지 못했습니다. Hierarchy에서 CockpitRig를 선택한 뒤 다시 실행하세요.", "확인");
                return;
            }
            var existing = rig.GetComponentInChildren<CockpitPanels>(true);
            if (existing != null)
            {
                if (!EditorUtility.DisplayDialog(Title, $"{rig.name} 아래에 이미 '{existing.name}'가 있습니다. 지우고 새로 만들까요? (Undo로 되돌릴 수 있음, 모니터는 그대로)", "새로 만들기", "취소"))
                    return;
                Undo.DestroyObjectImmediate(existing.gameObject);
            }
            var panels = CreateUnder(rig);
            Selection.activeGameObject = panels.gameObject;
            EditorSceneManager.MarkSceneDirty(rig.gameObject.scene);
            Debug.Log($"[DeltaAux] {rig.name}/{CockpitPanelsFactory.RootName} 생성 — Scene 뷰에서 편집 후 씬을 저장하세요.");
        }

        /// <summary>모니터(없으면) + 중앙 HUD · 랩 콘솔 생성 (씬 빌더도 사용). Undo 등록 포함.</summary>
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
                // 구가 콕핏을 감싸므로 클릭이 모니터에 걸리지 않게 (UI · 좌석을 바로 고를 수 있음)
                SceneVisibilityManager.instance.DisablePicking(monitor.gameObject, true);
            }
            return panels;
        }

        /// <summary>옛 아래 줄 계기판 이름 (Rebuild Lap Console이 지움).</summary>
        static readonly string[] OldPanels = { "Left Panel", "Center Panel", "Right Panel", CockpitPanelsFactory.LapRootName };

        [MenuItem("Tools/Rebuild Lap Console")]
        public static void RebuildLap()
        {
            if (!CheckNotPlaying()) return;
            var rig = FindRig();
            var panels = rig != null ? rig.GetComponentInChildren<CockpitPanels>(true) : null;
            if (panels == null)
            {
                EditorUtility.DisplayDialog(Title, "VR HUD Panels(CockpitPanels)가 없습니다. Tools > Create VR HUD + Lap Console을 먼저 실행하세요.", "확인");
                return;
            }
            var old = new System.Collections.Generic.List<GameObject>();
            foreach (Transform c in panels.transform)
                if (System.Array.IndexOf(OldPanels, c.name) >= 0) old.Add(c.gameObject);
            string names = old.Count > 0 ? string.Join(", ", old.ConvertAll(o => o.name)) : "(없음)";
            if (!EditorUtility.DisplayDialog(Title, $"{panels.name} 아래 {names}를 지우고 랩 콘솔 6분할을 새로 만듭니다. 중앙 HUD는 그대로입니다. (Undo 가능)", "다시 만들기", "취소"))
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
            Debug.Log($"[DeltaAux] {panels.name}/{CockpitPanelsFactory.LapRootName} 생성 — LapConsole 인스펙터(LapOffset · TiltAngle · CurveRadius · PanelSpacing)로 조정 후 씬을 저장하세요.");
        }

        /// <summary>
        /// 기존 씬 중앙 HUD를 최신으로: 십자선 아래 발칸 열 · 라이플 잔탄 세로 게이지와 고도계 옆 지면 화살표를 새로 만들고 (옛 롤 링 지면 표시는 지움),
        /// 잠깐 있던 수평 잔량 바(이제 HMD 시선 조준선 옆) · 없어진 레이저 게이지를 지움. 여러 번 실행해도 됨, 나머지는 그대로.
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
                EditorUtility.DisplayDialog(Title, "중앙 HUD(CockpitPanels.centerCanvas/Crosshair)가 없습니다. Tools > Create VR HUD + Lap Console을 먼저 실행하세요.", "확인");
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
            var down = cv.Find(CockpitPanelsFactory.DownMarkerName);   // 옛 롤 링 지면 표시 → 고도계 옆 화살표로 바뀜
            if (down != null) old.Add(down.gameObject);
            foreach (var n in CockpitPanelsFactory.RemovedCenterNames)   // 없어진 터널비전 게이지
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
            Debug.Log($"[DeltaAux] 중앙 HUD 갱신 — 세로 무기 게이지 · 고도계 옆 지면 화살표 (옛 것 {old.Count}개 교체). 씬을 저장하세요.");
        }

        [MenuItem("Tools/Add Monitor UI Canvas")]
        public static void AddCanvas()
        {
            if (!CheckNotPlaying()) return;
            var rig = FindRig();
            var root = rig != null ? rig.GetComponentInChildren<CockpitPanels>(true) : null;
            if (root == null)
            {
                EditorUtility.DisplayDialog("Monitor UI Canvas", "먼저 Tools > Create VR HUD + Lap Console로 모니터 UI 루트를 만드세요.", "확인");
                return;
            }
            // Scene 뷰 카메라가 보는 방향에 놓음 (없으면 위쪽 30°)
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

        /// <summary>3D 홀로그램 가산 재질 (에셋으로 두어야 빌드에 셰이더가 포함됨).</summary>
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
            EditorUtility.DisplayDialog("Monitor UI", "플레이 모드에서는 씬에 저장되지 않습니다. 재생을 멈춘 뒤 실행하세요.", "확인");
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
