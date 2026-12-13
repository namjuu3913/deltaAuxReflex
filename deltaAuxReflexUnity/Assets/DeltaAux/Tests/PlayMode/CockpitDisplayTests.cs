using System.Collections;
using System.Collections.Generic;
using DeltaAux.Audio;
using DeltaAux.Combat;
using DeltaAux.Flight;
using DeltaAux.Hud;
using DeltaAux.Input;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UI;

namespace DeltaAux.Tests
{
    /// <summary>
    /// 전방위 모니터 콕핏: UI는 360° 모니터 위에만 (계기 창 3개 · AR 6면 RenderTexture) · 기체 고정 ·
    /// 모니터 효과 · 터널비전 · 뒤쪽 표적 AR · VR 시선 방향 입력 → 기존 시선 락온 · 효과음.
    /// </summary>
    public sealed class CockpitDisplayTests
    {
        GameObject ship;
        Transform rig;
        Camera cam;
        CockpitDisplay display;
        TacticalHud hud;
        ShipTargeting targeting;
        ShipFlight flight;
        GazeTracker gaze;
        PilotCommand cmd;

        CockpitPanels panels;

        void Build(bool scenePanels = false)
        {
            ship = new GameObject("TestShip");
            ship.SetActive(false);
            int pl = LayerMask.NameToLayer(CombatLayers.Player);
            if (pl >= 0) ship.layer = pl;
            var rb = ship.AddComponent<Rigidbody>();
            rb.mass = 1f;
            rb.useGravity = false;
            ship.AddComponent<BoxCollider>().size = new Vector3(2f, 0.6f, 4f);
            ship.AddComponent<FlyByWire>();
            flight = ship.AddComponent<ShipFlight>();
            flight.CommandProvider = () => cmd;
            var t = ship.AddComponent<Targetable>();
            t.kind = ContactKind.Player;
            t.faction = Faction.Player;
            ship.AddComponent<PlayerHull>();
            rig = new GameObject("Rig").transform;
            rig.SetParent(ship.transform, false);
            rig.localPosition = new Vector3(0f, 0.15f, 0.5f);
            cam = new GameObject("Cam").AddComponent<Camera>();
            cam.transform.SetParent(rig, false);
            cam.fieldOfView = 80f;
            cam.farClipPlane = 5000f;
            targeting = ship.AddComponent<ShipTargeting>();
            targeting.aimOrigin = rig;
            targeting.viewCamera = cam;
            ship.AddComponent<ShipWeapons>();
            gaze = ship.AddComponent<GazeTracker>();
            gaze.readXrDevices = false;   // 헤드셋이 연결돼 있어도 테스트 시선만
            gaze.receive = false;
            gaze.xrGaze = GazeTracker.XrGazeMode.Off;
            ship.AddComponent<CockpitAudio>();
            display = ship.AddComponent<CockpitDisplay>();
            display.rig = rig;
            display.viewCamera = cam;
            hud = ship.AddComponent<TacticalHud>();
            hud.layout = TacticalHud.HudLayout.Cockpit;
            hud.cockpit = display;
            hud.rig = rig;
            hud.viewCamera = cam;
            if (scenePanels) panels = CockpitPanelsFactory.Create(rig, Vector3.zero);   // Tools > Create VR HUD + Lap Console과 같은 뼈대
            ship.SetActive(true);
            cmd = default;
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var t in Object.FindObjectsByType<Targetable>(FindObjectsSortMode.None)) Object.Destroy(t.gameObject);
            foreach (var r in Object.FindObjectsByType<RadarSensor>(FindObjectsSortMode.None)) Object.Destroy(r.gameObject);
            if (ship != null) Object.Destroy(ship);
            BulletSystem.Instance.Clear();
        }

        static Targetable Bot(Vector3 pos)
        {
            var go = new GameObject("Bot");
            go.SetActive(false);
            int el = LayerMask.NameToLayer(CombatLayers.Enemy);
            if (el >= 0) go.layer = el;
            go.AddComponent<Rigidbody>().useGravity = false;
            go.AddComponent<SphereCollider>().radius = 1.5f;
            var t = go.AddComponent<Targetable>();
            var e = go.AddComponent<EnemyBot>();
            e.approachForce = e.orbitForce = e.evadeForce = e.distanceSpring = 0f;
            go.transform.position = pos;
            go.SetActive(true);
            return t;
        }

        static IEnumerator Frames(int n, System.Action each = null)
        {
            for (int i = 0; i < n; i++)
            {
                each?.Invoke();
                yield return new WaitForFixedUpdate();
                yield return null;
            }
        }

        [UnityTest]
        public IEnumerator Ui_OnlyOnPanoramicMonitor_LockedToCockpit()
        {
            Build();
            yield return Frames(3);
            Assert.IsTrue(display.Built);
            Assert.IsTrue(hud.CenterDrawnOnMonitor, "중앙 HUD = 모니터 정면 (AR 앞면)");
            foreach (var s in new[] { display.Left, display.Right })
            {
                Assert.IsFalse(s.texture.useMipMap, "밉맵 없음");
                Assert.AreEqual(4, s.texture.antiAliasing, "MSAA 4x");
                Assert.IsTrue(s.camera.orthographic, "UI 전용 직교 카메라");
                Assert.AreEqual(s.texture, s.camera.targetTexture);
                Assert.AreEqual(RenderMode.ScreenSpaceCamera, s.canvas.renderMode);
                Assert.AreEqual(1 << CockpitDisplay.PanelLayer, s.camera.cullingMask, "UI 카메라는 UI 레이어만");
            }
            Assert.AreEqual(6, display.ArTextures.Length, "AR 큐브 6면");
            Assert.AreEqual(0, cam.cullingMask & (1 << CockpitDisplay.PanelLayer), "조종사 카메라엔 UI 무대가 안 보임");

            // 떠 있는 패널 없음: 조종사 쪽에 보이는 렌더러는 모니터(+ 좌석)뿐
            foreach (var r in rig.GetComponentsInChildren<Renderer>())
                Assert.IsTrue(r.GetComponent<PanoramicMonitor>() != null, $"모니터 밖 UI 렌더러: {r.name}");
            foreach (var c in rig.GetComponentsInChildren<Canvas>(true))   // 캔버스는 모니터 면에 붙은 것만 (시선 조준선)
            {
                var ui = c.GetComponent<MonitorUiCanvas>();
                Assert.IsNotNull(ui, $"모니터 면 밖 캔버스: {c.name}");
                Assert.AreEqual(ui.radius, c.transform.localPosition.magnitude, 1e-3f, $"{c.name}은 모니터 면에");
            }

            // 모니터에 UI가 묶임 (좌 · 우 창 · AR 6면) — PropertyBlock (재질 에셋은 그대로)
            var m = display.Monitor.Block;
            {
                Assert.AreEqual(0f, m.GetVector("_WindowMask").x, "중앙은 창이 아님");
                Assert.AreEqual(1f, m.GetVector("_WindowMask").y);
                Assert.AreEqual(display.Left.texture, m.GetTexture("_PanelL"));
                Assert.AreEqual(display.Right.texture, m.GetTexture("_PanelR"));
                for (int i = 0; i < 6; i++) Assert.AreEqual(display.ArTextures[i], m.GetTexture(CockpitDisplay.ArTexId(i)));
                Assert.AreEqual(-18f, m.GetVector("_RectL").x, 1e-4f);
                Assert.AreEqual(18f, m.GetVector("_RectR").x, 1e-4f);
                Assert.AreEqual(1f, m.GetFloat("_WindowsOn"));
            }

            // 기체 고정: 머리를 돌려도 모니터는 그대로, 반경 3.5 m
            Assert.AreEqual(3.5f, display.Monitor.radius, 1e-4f);
            Assert.IsTrue(display.Monitor.transform.IsChildOf(rig));
            Assert.IsFalse(display.Monitor.transform.IsChildOf(cam.transform), "머리를 따라다니면 안 됨");
            Quaternion before = display.Monitor.transform.rotation;
            Vector3 beforePos = display.Monitor.transform.position;
            cam.transform.localRotation = Quaternion.Euler(10f, 70f, 0f);
            cam.transform.localPosition = new Vector3(0.05f, 0.02f, 0f);
            yield return Frames(2);
            Assert.Less(Quaternion.Angle(before, display.Monitor.transform.rotation), 1e-3f);
            Assert.Less(Vector3.Distance(beforePos, display.Monitor.transform.position), 1e-4f);

            hud.visible = false;
            yield return null;
            Assert.AreEqual(0f, m.GetFloat("_WindowsOn"), "HUD 끄면 모니터 UI만 꺼짐");
        }

        [UnityTest]
        public IEnumerator Panic_DrivesWarnWaveAndGlitch_NoTunnelVision()
        {
            Build();
            yield return Frames(3);
            flight.SetBioState(BioState.Panic);
            yield return Frames(40);
            Assert.Greater(display.Monitor.warnWave, 0.1f, "패닉 → 외곽 경고 파동");
            Assert.Greater(display.Monitor.glitch, 0f, "패닉 → 글리치");
            Assert.IsFalse(display.Monitor.GetComponent<Renderer>().sharedMaterial.HasProperty("_Tunnel"), "터널비전 없음");

            flight.SetBioState(BioState.Calm);
            yield return Frames(80);
            Assert.AreEqual(0f, display.Monitor.glitch, 1e-4f, "패닉 해제 → 글리치 끔");
        }

        [UnityTest]
        public IEnumerator Hit_SendsPulseAndGlitchToMonitor()
        {
            Build();
            yield return Frames(3);
            ship.GetComponent<PlayerHull>().TakeDamage(20f, "test");
            yield return null;
            Assert.Greater(display.Monitor.HitPulse, 0.3f);
            Assert.Greater(display.Monitor.EffectiveGlitch, 0.2f);
            Assert.Greater(display.Monitor.Block.GetFloat(PanoramicMonitor.HitId), 0.2f, "셰이더 파라미터로 노출 (PropertyBlock)");
            yield return Frames(90);
            Assert.Less(display.Monitor.HitPulse, 0.3f, "감쇠");
        }

        [UnityTest]
        public IEnumerator Ar_MissileBehind_DrawnInItsRealDirection()
        {
            Build();
            yield return Frames(3);
            HomingMissile.Launch(MissileSpec.Enemy(), Faction.Enemy, ship.transform.position + new Vector3(0f, 0f, -700f),
                Quaternion.LookRotation(Vector3.forward), ship.GetComponent<Targetable>(), Vector3.zero);
            yield return Frames(5);
            Assert.AreEqual(2, hud.ArFaceOf(ship.transform.position + Vector3.back * 600f));
            Assert.Greater(hud.ArMarkerCounts[2], 0, "뒤쪽 미사일 → 뒤 면에 마커");
            Assert.AreEqual(0, hud.ArMarkerCounts[0], "앞 면엔 없음");
            Assert.Greater(hud.ArBearingArrows, 0, "기수 링에 실제 방위 화살표");
            Assert.IsNotNull(hud.ArFace(2));
        }

        [UnityTest]
        public IEnumerator Radar_360OnMonitor_Range10km()
        {
            Build();
            yield return Frames(3);
            var behind = Bot(new Vector3(0f, 0f, -3000f));     // 등 뒤 3 km (카메라 시야 밖)
            var far = Bot(new Vector3(0f, 0f, 10600f));        // 앞 10.6 km (범위 밖)
            yield return Frames(5);
            Assert.AreEqual(10000f, targeting.irstRange);
            Assert.IsTrue(targeting.IsIrstTracked(behind), "전방위 모니터: 뒤쪽도 감지");
            Assert.IsFalse(targeting.IsIrstTracked(far), "10 km 밖은 감지 안 함");
            Assert.AreEqual(10000f, ship.GetComponent<ShipWeapons>().RangeOf(Weapon.Missile), "미사일 락온 거리 10 km");
            Assert.GreaterOrEqual(cam.farClipPlane, targeting.irstRange, "범위 끝 적도 그려짐");
            Assert.AreEqual(10000f, cam.farClipPlane, "렌더 거리 10 km (viewDistance)");
        }

        [UnityTest]
        public IEnumerator Markers_OnSphere_NotCutAtCubeSeam()
        {
            Build();
            yield return Frames(3);
            var seam = Bot(Quaternion.Euler(-10f, 45f, 0f) * Vector3.forward * 150f);   // 큐브 앞 · 오른쪽 면 경계
            yield return Frames(15);
            Assert.Greater(hud.SphereMarkerCount, 0, "마커는 구면 위 작은 면에");
            HudSphereSlot slot = null;
            for (int i = 0; i < hud.SphereMarkerCount; i++)
            {
                var s = hud.SphereSlot(i);
                if (Vector3.Angle(s.canvas.transform.position - display.Pivot.position, seam.Position - display.Pivot.position) < 0.5f) slot = s;
            }
            Assert.IsNotNull(slot, "적 방향의 구면에 마커");
            Assert.AreEqual(slot.radius, slot.canvas.transform.localPosition.magnitude, 1e-3f, "구면 위");
            float d = Vector3.Distance(seam.Position, display.Pivot.position);
            Assert.AreEqual(Mathf.Min(d, hud.markerMaxDepth), slot.radius, 1f, "원근감: 표적 거리에");
            Assert.AreEqual(slot.radius * slot.radPerUnit, slot.canvas.transform.localScale.x, 1e-4f, "보이는 크기는 그대로");
            Assert.IsTrue(slot.Project(seam.Position, out var g));
            Assert.Less(g.magnitude, 1f, "마커 중심 = 적 방향");
            // 옆으로 2° 떨어진 점은 각도만큼 (구면 호 길이 그대로)
            Vector3 side = display.Pivot.position + Quaternion.AngleAxis(2f, display.Pivot.up) * (seam.Position - display.Pivot.position);
            Assert.IsTrue(slot.Project(side, out var g2));
            Assert.Greater(g2.x, 0f);
        }

        [UnityTest]
        public IEnumerator XrGazeDirection_LocksLookedAtEnemy_WithLockSound()
        {
            Build();
            yield return Frames(3);
            Bot(new Vector3(0f, 0f, 150f));
            var side = Bot(Quaternion.Euler(0f, 35f, 0f) * Vector3.forward * 150f);   // 기수 영역 밖
            var played = new List<string>();
            ship.GetComponent<CockpitAudio>().SoundPlayed += (id, cat) => played.Add(id);
            cmd = new PilotCommand { gazeAim = true };
            yield return Frames(20, () => gaze.FeedDirection(side.Position - cam.transform.position, "xr-eye"));
            Assert.IsTrue(gaze.IsActive);
            Assert.AreEqual("xr-eye", gaze.Source);
            Assert.AreEqual(side, targeting.LockTarget, "시선 방향의 적 락온");
            Assert.AreEqual("gaze", targeting.LastLockSource);
            CollectionAssert.Contains(played, "lock", "기존 락온 효과음");
        }

        [UnityTest]
        public IEnumerator VrHeadDirection_OutsideLockZone_AutoGazeAimWithoutButton()
        {
            Build();
            yield return Frames(3);
            Bot(new Vector3(0f, 0f, 150f));
            var side = Bot(Quaternion.Euler(0f, 35f, 0f) * Vector3.forward * 150f);   // 중앙 원형 UI(12.4°) 밖
            cmd = default;   // 버튼 없음

            // 정면을 보는 동안은 평소 (자동 시선 조준 아님)
            yield return Frames(10, () => gaze.FeedDirection(ship.transform.forward, "xr-head"));
            Assert.IsFalse(gaze.AutoActive);
            Assert.IsFalse(gaze.Held);

            // 머리를 영역 밖 적 쪽으로 → 버튼 없이 시선 조준선 + 그 적 락온
            yield return Frames(20, () => gaze.FeedDirection(side.Position - cam.transform.position, "xr-head"));
            Assert.Greater(gaze.OffAxisDeg, gaze.AutoEnterAngle);
            Assert.AreEqual(12.4f, gaze.AutoEnterAngle, 1e-3f, "중앙 원형 UI(롤 링) 반경");
            Assert.IsTrue(gaze.AutoActive, "락온 영역 밖 → 자동");
            Assert.IsTrue(gaze.IsActive, "시선 조준선 표시");
            Assert.AreEqual(side, targeting.LockTarget, "보고 있는 적 락온");
            Assert.AreEqual("gaze", targeting.LastLockSource);
            // 조준선은 구형 모니터 면 위, 조준 방향에
            var view = ship.GetComponent<GazeReticleView>();
            Assert.IsNotNull(view);
            Assert.IsTrue(view.Visible, "구면 위 시선 조준선");
            Assert.AreEqual(view.Reticle.radius, view.Reticle.transform.localPosition.magnitude, 1e-3f);
            float tgtDist = Vector3.Distance(side.Position, display.Pivot.position);
            Assert.AreEqual(Mathf.Min(tgtDist, view.maxDepth), view.Reticle.radius, 1f, "원근감: 락온 대상 깊이");
            Assert.Less(Vector3.Angle(view.Reticle.transform.position - display.Pivot.position, gaze.AimDirection), 0.5f, "조준 방향에");

            // 경계 바로 안쪽(여유 안)은 유지, 충분히 들어오면 해제
            float edge = gaze.AutoEnterAngle - gaze.autoHysteresisDeg * 0.5f;
            yield return Frames(3, () => gaze.FeedDirection(Quaternion.Euler(0f, edge, 0f) * ship.transform.forward, "xr-head"));
            Assert.IsTrue(gaze.AutoActive, "경계에서 깜빡이지 않음");
            yield return Frames(3, () => gaze.FeedDirection(ship.transform.forward, "xr-head"));
            Assert.IsFalse(gaze.AutoActive, "중앙으로 돌아오면 해제");
            Assert.IsFalse(gaze.IsActive);
            Assert.IsFalse(view.Visible);
        }

        [UnityTest]
        public IEnumerator CenterHud_GroundMarker_PointsAtGround()
        {
            Build(scenePanels: true);
            ship.GetComponent<Rigidbody>().isKinematic = true;
            yield return Frames(3);
            Assert.IsNotNull(panels.downMarker, "고도계 옆 지면 화살표");
            Assert.AreEqual(CockpitPanelsFactory.AltDownArrowName, panels.downMarker.name);
            Assert.IsNull(panels.centerCanvas.transform.Find(CockpitPanelsFactory.DownMarkerName), "롤 링 지면 표시는 없어짐");
            Vector3 Down() => panels.downMarker.localRotation * Vector3.down;

            ship.transform.rotation = Quaternion.identity;
            yield return null;
            Assert.Less(Down().y, -0.99f, "수평 비행 → 아래");
            Assert.AreEqual(1f, panels.downGroup.alpha, 0.01f);

            ship.transform.rotation = Quaternion.Euler(0f, 0f, -60f);
            yield return null;
            Assert.Greater(Down().x, 0.8f, "오른쪽 롤 → 지면은 오른쪽");

            ship.transform.rotation = Quaternion.Euler(0f, 0f, 180f);
            yield return null;
            Assert.Greater(Down().y, 0.99f, "뒤집히면 위");

            ship.transform.rotation = Quaternion.Euler(90f, 0f, 0f);
            yield return null;
            Assert.Less(panels.downGroup.alpha, 0.05f, "방향이 애매하면 흐려짐");
        }

        [UnityTest]
        public IEnumerator Hmd_DownMarker_PointsAtGround()
        {
            Build();
            ship.GetComponent<Rigidbody>().isKinematic = true;
            cmd = new PilotCommand { gazeAim = true };
            yield return Frames(5, () => gaze.FeedDirection(ship.transform.forward, "xr-head"));
            var view = ship.GetComponent<GazeReticleView>();
            Assert.IsTrue(view.Visible, "HMD 조준선");
            Assert.IsNotNull(view.DownMarker, "HMD 지면 표시");
            Vector3 Down() => view.DownMarker.localRotation * Vector3.down;   // 표시가 가리키는 조준선 캔버스 방향

            ship.transform.rotation = Quaternion.identity;
            yield return Frames(1, () => gaze.FeedDirection(ship.transform.forward, "xr-head"));
            Assert.Less(Down().y, -0.97f, "수평 비행 → 아래");
            Assert.AreEqual(1f, view.DownGroup.alpha, 0.05f);

            ship.transform.rotation = Quaternion.Euler(0f, 0f, -60f);   // 오른 날개 아래로
            yield return Frames(1, () => gaze.FeedDirection(ship.transform.forward, "xr-head"));
            Assert.Greater(Down().x, 0.8f, "오른쪽 롤 → 지면은 오른쪽");

            ship.transform.rotation = Quaternion.Euler(0f, 0f, 180f);   // 뒤집힘
            yield return Frames(1, () => gaze.FeedDirection(ship.transform.forward, "xr-head"));
            Assert.Greater(Down().y, 0.97f, "뒤집히면 지면은 위");
        }

        [UnityTest]
        public IEnumerator Hmd_AmmoBars_ShrinkInward_AndChangeColor()
        {
            Assert.AreEqual(HmdGauges.AmmoColor(1f), HmdGauges.AmmoColor(2f), "클램프");
            Color full = HmdGauges.AmmoColor(1f), empty = HmdGauges.AmmoColor(0f);
            Assert.Greater(full.b, 0.8f, "가득 = 흰색 계열");
            Assert.Greater(empty.r, 0.9f);
            Assert.Less(empty.g, 0.3f, "바닥 = 빨강");
            Assert.Less(HmdGauges.AmmoColor(0.3f).b, full.b, "줄수록 따뜻한 색");

            Build(scenePanels: true);
            yield return Frames(5);
            Assert.AreEqual("GunHeat", panels.gunHeatFill.parent.name, "중앙 HUD는 원래 세로 게이지");

            // 사격으로 열을 올린 뒤 HMD 조준선을 켜서 확인
            var w = ship.GetComponent<ShipWeapons>();
            cmd = new PilotCommand { lockOn = true, shoot = true };   // 락온 버튼 없이 발사 = 근접 공격
            for (int i = 0; i < 600 && w.GunHeat < 0.45f; i++) yield return Frames(1);
            Assert.Greater(w.GunHeat, 0.3f, "발칸 연사로 열이 오름");
            cmd = new PilotCommand { gazeAim = true };
            yield return Frames(3, () => gaze.FeedDirection(ship.transform.forward, "xr-head"));
            var view = ship.GetComponent<GazeReticleView>();
            Assert.IsTrue(view.Visible);
            Assert.Less(view.GunFill.parent.localPosition.x, 0f, "발칸 = 왼쪽");
            Assert.Greater(view.RifleFill.parent.localPosition.x, 0f, "레일건 = 오른쪽");
            Assert.AreEqual(w.GunHeat, view.GunFill.anchorMin.x, 0.08f, "왼쪽 바는 바깥 끝이 안쪽으로 내려옴");
            Assert.AreEqual(1f, view.GunFill.anchorMax.x, 0.001f, "안쪽 끝 고정");
            Assert.AreEqual(1f, view.RifleFill.anchorMax.x, 0.01f, "레일건 가득");
            Assert.Less(view.GunGraphic.color.b, view.RifleGraphic.color.b - 0.1f, "쓸수록 색이 바뀜");
        }

        [UnityTest]
        public IEnumerator ScenePanels_ReplaceRuntimeWindows_AndShowLiveData()
        {
            Build(scenePanels: true);
            Bot(new Vector3(0f, 30f, 150f));
            yield return Frames(10);
            Assert.AreEqual(panels, display.ScenePanels, "씬 패널 인식");
            Assert.IsFalse(display.HasWindows, "씬 패널이 있으면 런타임 계기 창은 안 만듦");
            Assert.AreEqual(0f, display.Monitor.Block.GetFloat("_WindowsOn"));
            Assert.AreEqual(LapConsole.SlotCount, panels.canvases.Length, "중앙 HUD + 랩 콘솔 캔버스 5 (아래 중앙은 3D 홀로그램)");
            Assert.IsTrue(panels.HasCenter);
            Assert.IsFalse(hud.CenterDrawnOnMonitor, "씬 중앙 HUD가 있으면 런타임 중앙 HUD는 안 그림");
            var sceneMonitor = rig.GetComponentInChildren<PanoramicMonitor>();
            Assert.AreEqual(sceneMonitor, display.Monitor, "씬 모니터를 그대로 씀");
            Assert.AreEqual(sceneMonitor.transform, display.Pivot);
            foreach (var c in panels.canvases)
            {
                Assert.AreEqual(RenderMode.WorldSpace, c.renderMode);
                Assert.IsTrue(c.transform.IsChildOf(rig), "CockpitRig 아래 (기체 고정)");
                Assert.Greater(Vector3.Dot(c.transform.forward, (c.transform.position - panels.transform.position).normalized), 0.6f, "조종사를 향함");
            }
            // 중앙 HUD: 모니터 구면
            var cc = panels.centerCanvas;
            Assert.AreEqual(CockpitPanelsFactory.UiRadius, cc.transform.localPosition.magnitude, 1e-3f, "모니터 면에 붙음");
            var cg = cc.GetComponentInChildren<Graphic>(true);
            Assert.AreEqual(MonitorUiCanvas.ShaderName, cg.material.shader.name, "구면 UI 셰이더");
            Assert.IsNotNull(cg.GetComponent<MonitorCurveMesh>(), "곡면 메시 쪼개기");
            Assert.AreEqual(1f, Shader.GetGlobalVector(MonitorUiCanvas.EyeId).w, "셰이더에 눈 위치");
            Assert.Less(Vector3.Distance((Vector3)Shader.GetGlobalVector(MonitorUiCanvas.EyeId), panels.transform.position), 1e-3f);
            Assert.AreEqual(0f, Mathf.DeltaAngle(0f, cc.transform.localEulerAngles.y), 0.01f, "중앙 HUD");
            var cr = (RectTransform)cc.transform;
            float halfH = cr.sizeDelta.y * 0.5f * cr.localScale.y;
            Assert.AreEqual(40f, Mathf.Atan(halfH / CockpitPanelsFactory.UiRadius) * Mathf.Rad2Deg, 0.01f);

            // 랩 콘솔: 평면 캔버스 (구면 셰이더 · MonitorUiCanvas 없음), 무릎 쪽 아래
            var lap = panels.GetComponentInChildren<LapConsole>();
            Assert.IsNotNull(lap);
            foreach (var s in lap.Slots)
            {
                Assert.IsNotNull(s);
                Assert.IsNull(s.GetComponent<MonitorUiCanvas>(), "랩 콘솔은 구면 아님");
                Assert.IsNull(s.GetComponentInChildren<MonitorCurveMesh>(true));
                Assert.Less(s.localPosition.y, -0.2f, "눈보다 아래 (무릎)");
                Assert.Less(s.localPosition.magnitude, 1f, "손 닿는 거리");
            }
            Assert.IsNotNull(lap.center.GetComponent<GraphicRaycaster>(), "메인 콘솔 = 조작형 (레이캐스트)");
            AssertLapLayout(lap);

                        // 값 연결
            StringAssert.Contains("VULCAN", panels.weaponSystemText.text);
            StringAssert.Contains("HULL", panels.consoleStatusText.text);
            Assert.AreEqual("NO RECEIVER", StripTags(panels.eegLinkText.text));
            Assert.AreEqual("CALM", panels.bioStateText.text);
            Assert.Greater(panels.ActiveRadarBlips, 0, "IRST 접촉 → 레이더 표시");
            Assert.Greater(panels.holoMap.ActiveBlips, 0, "500 m 3D 홀로그램 점");
            Assert.IsNull(panels.rwrArea, "평면 RWR 대신 홀로그램 구 표면");
            StringAssert.Contains("NO MODE CONTROLLER", panels.fbwDetailText.text, "FBW 모드 컨트롤러 없으면 안내");
            StringAssert.StartsWith("SYS:", panels.sysText.text);
            Assert.IsNull(panels.centerCanvas.transform.Find("Crosshair/Laser1"), "레이저 게이지 없음 (레이저 제거)");

            // 피치 · 헤딩 각도계는 씬 HUD가 아니라 모니터 셰이더가 360°로 (월드 수평 고정)
            Assert.AreEqual(0, panels.pitchTapes.Length);
            Assert.AreEqual(0, panels.headingStrips.Length);
            var mat = display.Monitor.Material;
            Assert.IsNotNull(mat);
            Assert.IsTrue(mat.HasProperty("_GaugeOn") && mat.HasProperty("_Columns") && mat.HasProperty("_BandDeg"), "360° 각도계 · 세로 패널 셰이더");
            Assert.AreEqual(1f, mat.GetFloat("_GaugeOn"));

            flight.SetBioState(BioState.Panic);
            yield return Frames(20);
            Assert.AreEqual("PANIC", panels.bioStateText.text);
            Assert.IsNull(panels.centerCanvas.transform.Find("Tunnel"), "터널비전 게이지 없음");
        }

        [UnityTest]
        public IEnumerator LapConsole_InspectorTuningReflows_AndPlaceholdersReady()
        {
            Build(scenePanels: true);
            yield return Frames(3);
            var lap = panels.GetComponentInChildren<LapConsole>();
            Vector3 before = lap.outerRight.localPosition;

            // VR 미세조정: 실행 중 값 변경 → 다음 프레임에 다시 배치
            lap.LapOffset = new Vector3(0.02f, -0.45f, 0.40f);
            lap.TiltAngle = 45f;
            lap.CurveRadius = 0.5f;
            lap.PanelSpacing = 0.02f;
            lap.Apply();
            yield return null;
            Assert.AreNotEqual(before, lap.outerRight.localPosition);
            Assert.AreEqual(lap.LapOffset.x, lap.center.localPosition.x, 1e-4f, "중앙 패널 = LapOffset");
            Assert.AreEqual(lap.LapOffset.z, lap.center.localPosition.z, 1e-4f);
            AssertLapLayout(lap);
            lap.TiltAngle = 55f;
            lap.CurveRadius = 0.8f;
            lap.PanelSpacing = 0f;
            lap.Apply();
            AssertLapLayout(lap);

            // 메인 콘솔: 탭 · 페이지 (조작형 확장 자리)
            var screen = lap.center.GetComponent<LapConsoleScreen>();
            Assert.IsNotNull(screen);
            Assert.AreEqual(CockpitPanelsFactory.ConsolePages.Length, screen.pages.Count);
            Assert.AreEqual(0, screen.CurrentPage);
            screen.tabs[2].onClick.Invoke();   // 레이 · 터치 입력과 같은 경로
            Assert.AreEqual(2, screen.CurrentPage);
            Assert.IsTrue(screen.pages[2].gameObject.activeSelf);
            Assert.IsFalse(screen.pages[0].gameObject.activeSelf);
            Assert.IsTrue(screen.tabs[2].targetGraphic.raycastTarget, "탭은 레이캐스트 대상");
            var extra = new GameObject("PageTest", typeof(RectTransform)).GetComponent<RectTransform>();
            extra.SetParent(screen.pageArea, false);
            int idx = screen.RegisterPage(extra);
            screen.ShowPage(idx);
            Assert.IsTrue(extra.gameObject.activeSelf);
            Assert.IsFalse(screen.pages[2].gameObject.activeSelf);

            // 둥근 패널 바탕
            var bg = lap.outerLeft.Find("Background").GetComponent<Image>();
            Assert.IsNotNull(bg.sprite, "둥근 모서리 스프라이트");
            Assert.AreEqual(Image.Type.Sliced, bg.type);
        }

        [UnityTest]
        public IEnumerator LapConsole_DragPanel_AutoAligns_Snaps_NoOverlap()
        {
            Build(scenePanels: true);
            yield return Frames(2);
            var lap = panels.GetComponentInChildren<LapConsole>();
            var outer = lap.outerRight;
            var p = outer.GetComponent<LapPanel>();
            Assert.IsNotNull(p, "패널마다 LapPanel");
            Assert.IsNotEmpty(typeof(LapPanel).GetCustomAttributes(typeof(SelectionBaseAttribute), false), "클릭 = 패널 전체 선택");
            var tilt = Quaternion.Euler(lap.TiltAngle, 0f, 0f);

            // 1) 바깥으로 10° · 위로 9 cm · 조종석 쪽으로 4 cm 끌기 → 각도 · 높이 · 앞뒤로 저장, 기울기 · 방향 자동 정렬
            //    (회전 도구로 돌린 것은 rotationOffset으로 저장 — 아래 회전 단계에서 확인)
            float a = lap.DefaultAngles[4] + 10f;
            outer.localPosition = ArcPos(lap, a, 0.09f, -0.04f);
            lap.Apply();
            Assert.AreEqual(10f, p.angleOffset, 0.01f, "원호 각도로 저장");
            Assert.AreEqual(0.09f, p.heightOffset, 1e-4f, "높이로 저장");
            Assert.AreEqual(-0.04f, p.depthOffset, 1e-4f, "조종석 쪽으로 당김");
            Assert.Less(Quaternion.Angle(outer.localRotation, Quaternion.Euler(0f, a, 0f) * tilt), 0.01f, "TiltAngle · 조종사를 향함");
            Assert.Less(Vector3.Distance(ArcPos(lap, a, 0.09f, -0.04f), outer.localPosition), 1e-4f, "놓은 자리 그대로");
            // 옆으로 조금 끌 때 곡률로 생기는 앞뒤 어긋남은 스냅으로 흡수
            p.ResetOffsets();
            lap.Apply();
            outer.localPosition = ArcPos(lap, lap.DefaultAngles[4] + 5f, 0f, 0.006f);
            lap.Apply();
            Assert.AreEqual(0f, p.depthOffset, "앞뒤 스냅");

            // 2) 기본 자리 근처에 놓으면 자석 스냅
            outer.localPosition = ArcPos(lap, lap.DefaultAngles[4] + 0.8f, 0.005f);
            lap.Apply();
            Assert.AreEqual(0f, p.angleOffset);
            Assert.AreEqual(0f, p.heightOffset);

            // 3) 이웃 높이에 스냅: 안쪽 패널(정사각형)과 위 가장자리 맞춤
            float topAlign = (lap.innerRight.sizeDelta.y - outer.sizeDelta.y) * 0.5f * lap.PanelScale;
            outer.localPosition = ArcPos(lap, lap.DefaultAngles[4], topAlign + 0.006f);
            lap.Apply();
            Assert.AreEqual(topAlign, p.heightOffset, 1e-5f, "이웃 위 가장자리에 붙음");
            p.ResetOffsets();
            lap.Apply();

            // 회전: 돌린 만큼 자동 정렬 방향 기준으로 저장 (작은 각도는 0으로)
            var auto = outer.localRotation;
            outer.localRotation = auto * Quaternion.Euler(0f, 20f, 5f);
            lap.Apply();
            Assert.AreEqual(20f, p.rotationOffset.y, 0.02f, "좌우로 돌림");
            Assert.AreEqual(5f, p.rotationOffset.z, 0.02f, "롤");
            Assert.Less(Quaternion.Angle(outer.localRotation, Quaternion.Euler(0f, lap.RowAngles[4], 0f) * tilt * Quaternion.Euler(0f, 20f, 5f)), 0.05f,
                "자동 정렬(롤로 넓어지면 살짝 밀림) 위에 회전 유지");
            outer.localPosition = ArcPos(lap, lap.DefaultAngles[4] + 6f, 0f);   // 돌린 채 옮겨도 회전 유지
            lap.Apply();
            Assert.AreEqual(20f, p.rotationOffset.y, 0.02f);
            outer.localRotation = outer.localRotation * Quaternion.Euler(0.5f, 0f, 0f);
            lap.Apply();
            Assert.AreEqual(0f, p.rotationOffset.x, "작은 회전은 스냅");
            p.ResetOffsets();
            lap.Apply();
            Assert.Less(Quaternion.Angle(outer.localRotation, auto), 0.01f);

            // 4) 겹침 방지: 안쪽 패널을 중앙 쪽으로 밀어도 막힘, 중앙을 오른쪽으로 끌면 오른쪽 패널들이 밀려남
            lap.innerRight.localPosition = ArcPos(lap, lap.DefaultAngles[3] - 12f, 0f);
            lap.Apply();
            Assert.AreEqual(lap.DefaultAngles[3], lap.RowAngles[3], 0.01f, "중앙과 안 겹침");
            lap.innerRight.GetComponent<LapPanel>().ResetOffsets();
            lap.center.localPosition = ArcPos(lap, 12f, 0f);
            lap.Apply();
            Assert.AreEqual(12f, lap.center.GetComponent<LapPanel>().angleOffset, 0.01f);
            Assert.Greater(lap.RowAngles[3], lap.DefaultAngles[3] + 1f, "오른쪽 패널 밀림");
            AssertLapLayout(lap);   // 여전히 안 겹침 · 원형은 중앙 바로 아래

            // 5) 3D 구형 맵: 앞뒤까지 자유롭게, 패널 속으로 끌면 밖으로 밀림
            var bottom = lap.bottomCenter.GetComponent<LapPanel>();
            float r = lap.bottomCenter.sizeDelta.y * 0.5f * lap.PanelScale;
            var cr = lap.center.localRotation;
            lap.bottomCenter.localPosition += cr * new Vector3(0.03f, -0.02f, -0.05f);   // 오른쪽 · 아래 · 조종사 쪽
            lap.Apply();
            Assert.AreEqual(0.03f, bottom.sideOffset, 1e-4f, "좌우");
            Assert.AreEqual(-0.02f, bottom.heightOffset, 1e-4f, "높이");
            Assert.AreEqual(-0.05f, bottom.depthOffset, 1e-4f, "앞뒤도 자유");
            lap.bottomCenter.localPosition = lap.center.localPosition;   // 중앙 패널 한가운데로
            lap.Apply();
            Assert.GreaterOrEqual(PanelDistance(lap.center, lap.bottomCenter.localPosition, lap.PanelScale), r + lap.PanelSpacing - 1e-4f, "패널 밖으로 밀림");
            Assert.Less((Quaternion.Inverse(cr) * (lap.bottomCenter.localPosition - lap.center.localPosition)).z, 0f, "조종사 쪽으로");

            // 6) followCenter 끄면 중앙 패널을 옮겨도 구형 맵은 그대로
            bottom.ResetOffsets();
            bottom.followCenter = false;
            lap.Apply();
            var stay = lap.bottomCenter.localPosition;
            lap.center.localPosition = ArcPos(lap, 20f, 0f);
            lap.Apply();
            Assert.Less(Vector3.Distance(stay, lap.bottomCenter.localPosition), 1e-5f, "따로 움직임");
            bottom.followCenter = true;
            lap.Apply();
            Assert.Greater(Vector3.Distance(stay, lap.bottomCenter.localPosition), 0.01f, "다시 중앙을 따라감");
        }

        [UnityTest]
        public IEnumerator LapConsole_MirrorLeftToRight_ThenFitMainConsoleToGap()
        {
            Build(scenePanels: true);
            yield return Frames(2);
            var lap = panels.GetComponentInChildren<LapConsole>();
            LapPanel P(RectTransform r) => r.GetComponent<LapPanel>();
            // 왼쪽만 손봄: 바깥으로 벌리고 · 높이 · 앞뒤 · 회전
            P(lap.innerLeft).angleOffset = -5f;
            P(lap.outerLeft).angleOffset = -8f;
            P(lap.outerLeft).heightOffset = 0.02f;
            P(lap.outerLeft).depthOffset = -0.03f;
            P(lap.outerLeft).rotationOffset = new Vector3(4f, 6f, 2f);
            lap.Apply();
            float l0 = lap.RowAngles[0], l1 = lap.RowAngles[1];

            lap.MirrorLeftToRight();
            Assert.AreEqual(-l1, lap.RowAngles[3], 0.01f, "안쪽 대칭");
            Assert.AreEqual(-l0, lap.RowAngles[4], 0.01f, "바깥 대칭");
            Assert.AreEqual(0.02f, P(lap.outerRight).heightOffset, 1e-6f);
            Assert.AreEqual(-0.03f, P(lap.outerRight).depthOffset, 1e-6f);
            Assert.AreEqual(new Vector3(4f, -6f, -2f), P(lap.outerRight).rotationOffset, "회전 y · z 반대");
            var mL = lap.outerLeft.localPosition;
            var mR = lap.outerRight.localPosition;
            Assert.AreEqual(mL.x, -mR.x, 1e-4f, "위치 거울");
            Assert.AreEqual(mL.y, mR.y, 1e-4f);
            Assert.AreEqual(mL.z, mR.z, 1e-4f);

            // 빈틈만큼 메인 콘솔 키움: 양옆 자리 그대로, 안쪽 패널과 딱 PanelSpacing
            var abs = (float[])lap.RowAngles.Clone();
            float k = lap.FitCenterToGap();
            Assert.Greater(k, 1.05f, "벌린 만큼 커짐");
            Assert.AreEqual(k, P(lap.center).scale);
            Assert.AreEqual(lap.PanelScale * k, lap.center.localScale.x, 1e-7f, "글자 · 게이지 함께");
            for (int i = 0; i < 5; i++) Assert.AreEqual(abs[i], lap.RowAngles[i], 0.01f, "양옆 패널 자리 유지");
            float before = lap.RowAngles[1];
            P(lap.center).scale = k * 1.02f;   // 조금만 더 키우면 안쪽 패널이 밀려남 = 딱 맞게 채웠음
            lap.Apply();
            Assert.Less(lap.RowAngles[1], before - 0.01f, "빈틈 다 씀");
            P(lap.center).scale = k;
            lap.Apply();
            Assert.Less(PanelDistance(lap.center, lap.bottomCenter.localPosition, lap.PanelScale * k) -
                        (lap.bottomCenter.sizeDelta.y * lap.PanelScale * 0.5f + lap.PanelSpacing), 1e-3f, "구형 맵은 커진 콘솔 바로 아래");
        }

        /// <summary>점에서 패널 사각형까지 거리 (m, 부모 좌표).</summary>
        static float PanelDistance(RectTransform panel, Vector3 c, float scale)
        {
            Vector3 l = Quaternion.Inverse(panel.localRotation) * (c - panel.localPosition);
            float hw = panel.sizeDelta.x * scale * 0.5f, hh = panel.sizeDelta.y * scale * 0.5f;
            return (l - new Vector3(Mathf.Clamp(l.x, -hw, hw), Mathf.Clamp(l.y, -hh, hh), 0f)).magnitude;
        }

        /// <summary>원호 각도 · 면 위쪽 높이 · 면에 수직 앞뒤(- = 조종석 쪽) → 부모 좌표.</summary>
        static Vector3 ArcPos(LapConsole lap, float angle, float height, float depth = 0f)
        {
            var yaw = Quaternion.Euler(0f, angle, 0f);
            return lap.ArcCenterLocal + yaw * new Vector3(0f, 0f, lap.CurveRadius)
                   + yaw * Quaternion.Euler(lap.TiltAngle, 0f, 0f) * new Vector3(0f, height, depth);
        }

        [UnityTest]
        public IEnumerator HoloMap_SphereBlipsDropLines_RwrLevels()
        {
            Build(scenePanels: true);
            var near = Bot(new Vector3(200f, 80f, 300f));     // 오른쪽 위 앞, 500 m 안
            Bot(new Vector3(0f, 0f, 1500f));                    // 500 m 밖 → 점 없음
            yield return Frames(5);
            var holo = panels.holoMap;
            var lap = panels.GetComponentInChildren<LapConsole>();
            Assert.IsNotNull(holo);
            Assert.AreEqual(lap.bottomCenter, holo.transform, "중앙 패널 아래 슬롯");
            Assert.IsNull(holo.GetComponent<Canvas>(), "평면 UI 아님");
            Assert.AreEqual(2f * holo.HoloRadius, lap.bottomCenter.sizeDelta.x * lap.PanelScale, 1e-4f, "슬롯 크기 = 구 지름 (배치 · 여백)");
            Assert.AreEqual(holo.HoloRadius, holo.Root.lossyScale.x, 1e-4f, "구 로컬 1 = HoloRadius m");
            Assert.Less(Quaternion.Angle(holo.Root.rotation, ship.transform.rotation), 0.1f, "적도면 = 기체 수평");
            var mr = holo.Root.GetComponentInChildren<MeshRenderer>();
            Assert.AreEqual(HoloTacticalMap.ShaderName, mr.sharedMaterial.shader.name, "가산 발광 홀로그램");

            // 3D 점: 기체 로컬 / MaxRange, 수직선
            Assert.AreEqual(1, holo.ActiveBlips, "500 m 안만");
            Vector3 expect = ship.transform.InverseTransformPoint(near.Position) / holo.MaxRange;
            Assert.Less(Vector3.Distance(expect, holo.BlipLocal(0)), 1e-3f, "InverseTransformPoint / MaxRange");
            Assert.AreEqual(1, holo.DropLineCount, "점마다 수직선");

            // RWR: 방출 중 레이더 = 탐색(주황), 나를 락온 = 빨강 — 구 표면, 위협 방향
            var rgo = new GameObject("Radar");
            var rpos = new Vector3(-1500f, -300f, 200f);
            rgo.transform.SetPositionAndRotation(rpos, Quaternion.LookRotation(ship.transform.position - rpos));
            var radar = rgo.AddComponent<RadarSensor>();
            radar.faction = Faction.Enemy;
            radar.search = false;
            radar.ReseedForTest(7);
            yield return Frames(2);
            Vector3 dir = ship.transform.InverseTransformDirection(radar.Origin - ship.transform.position).normalized;
            Assert.Less(RwrIndex(holo, dir), 0, "송신 중이어도 나를 탐지하기 전엔 모름");
            var shipT = ship.GetComponent<Targetable>();
            radar.Scan();
            Assume.That(RwrSymbols.Detects(radar, shipT), "레이더 탐지 (환경 의존)");
            yield return Frames(2);
            int k = RwrIndex(holo, dir);
            Assert.GreaterOrEqual(k, 0, "나를 탐지한 레이더 방향에 RWR 마커");
            Assert.AreEqual(1f, holo.RwrLocal(k).magnitude, 1e-3f, "구 표면");
            Assert.AreEqual(HoloTacticalMap.RwrLevel.Search, holo.RwrLevelAt(k), "탐색 = 주황");
            Assume.That(radar.Lock(ship.GetComponent<Targetable>()), "레이더 락온 (환경 의존)");
            yield return Frames(2);
            k = RwrIndex(holo, dir);
            Assert.GreaterOrEqual(k, 0);
            Assert.AreEqual(HoloTacticalMap.RwrLevel.Lock, holo.RwrLevelAt(k), "락온 = 빨강");

            // 풀 재사용: 점이 사라지면 숨기고 (파괴 아님), 다시 나타나면 같은 오브젝트
            var blip0 = holo.Root.GetComponentsInChildren<MeshRenderer>(true);
            int before = blip0.Length;
            Object.Destroy(near.gameObject);
            Object.Destroy(rgo);
            yield return Frames(2);
            Assert.AreEqual(0, holo.ActiveBlips);
            Assert.AreEqual(0, holo.DropLineCount);
            Assert.AreEqual(before, holo.Root.GetComponentsInChildren<MeshRenderer>(true).Length, "풀: 오브젝트 수 그대로");

            panels.SetVisible(false);
            Assert.IsFalse(holo.Visible);
            panels.SetVisible(true);
            Assert.IsTrue(holo.Visible);
        }

        static int RwrIndex(HoloTacticalMap holo, Vector3 dir)
        {
            for (int i = 0; i < holo.ActiveRwrMarkers; i++)
                if (Vector3.Dot(holo.RwrLocal(i), dir) > 0.999f) return i;
            return -1;
        }

        /// <summary>
        /// 랩 콘솔 배치 검사: 비율 · 기울기 · 원호 · 패널끼리 겹침 없음(원호 축 기준 각도 구간이 떨어져 있음 + 여백).
        /// </summary>
        static void AssertLapLayout(LapConsole lap)
        {
            float Ratio(RectTransform r) => r.sizeDelta.x / r.sizeDelta.y;
            Assert.AreEqual(1.6f, Ratio(lap.outerLeft), 0.05f, "바깥 1.6:1");
            Assert.AreEqual(1.6f, Ratio(lap.outerRight), 0.05f);
            Assert.AreEqual(1f, Ratio(lap.innerLeft), 1e-3f, "안쪽 1:1");
            Assert.AreEqual(1f, Ratio(lap.innerRight), 1e-3f);
            Assert.AreEqual(2f / 3f, Ratio(lap.center), 1e-3f, "중앙 2:3");
            Assert.AreEqual(1f, Ratio(lap.bottomCenter), 1e-3f, "원");

            var root = lap.transform.parent;   // 눈
            Vector3 axis = lap.ArcCenterLocal;
            var row = lap.Row;
            var lo = new float[row.Length];
            var hi = new float[row.Length];
            var corners = new Vector3[4];
            for (int i = 0; i < row.Length; i++)
            {
                // 기울기: 화면 위쪽이 TiltAngle만큼 뒤로 (수직 기준)
                Vector3 up = root.InverseTransformDirection(row[i].up);
                Assert.AreEqual(lap.TiltAngle, Mathf.Acos(Mathf.Clamp(up.y, -1f, 1f)) * Mathf.Rad2Deg, 0.05f, "TiltAngle");
                // 같은 높이 (세로 중심 정렬), 원호 위
                Assert.AreEqual(lap.LapOffset.y, row[i].localPosition.y, 1e-4f, "세로 중심 정렬");
                var flat = row[i].localPosition - axis;
                flat.y = 0f;
                Assert.AreEqual(lap.CurveRadius, flat.magnitude, 1e-4f, "원호 반경");
                lo[i] = float.MaxValue;
                hi[i] = float.MinValue;
                row[i].GetWorldCorners(corners);
                foreach (var c in corners)
                {
                    var d = root.InverseTransformPoint(c) - axis;
                    float a = Mathf.Atan2(d.x, d.z);
                    lo[i] = Mathf.Min(lo[i], a);
                    hi[i] = Mathf.Max(hi[i], a);
                }
                if (i > 0) Assert.Greater(row[i].localPosition.x, row[i - 1].localPosition.x, "왼쪽 → 오른쪽");
            }
            for (int i = 1; i < row.Length; i++)
            {
                // 평면 패널은 볼록 → 축 기준 각도 구간이 안 겹치면 패널도 안 겹침
                float gapRad = lo[i] - hi[i - 1];
                Assert.Greater(gapRad, -1e-5f, $"{row[i - 1].name} ↔ {row[i].name} 겹침");   // PanelSpacing 0 = 딱 붙음 (겹침 아님)
                float rMin = lap.CurveRadius - Mathf.Max(row[i].sizeDelta.y, row[i - 1].sizeDelta.y) * lap.PanelScale * 0.5f * Mathf.Sin(lap.TiltAngle * Mathf.Deg2Rad);
                Assert.GreaterOrEqual(gapRad * rMin, lap.PanelSpacing * 0.95f, "여백");
            }
            // 원형: 중앙 패널과 같은 면, 바로 아래 · 여백만큼
            Assert.Less(Quaternion.Angle(lap.center.localRotation, lap.bottomCenter.localRotation), 0.01f, "중앙과 같은 면");
            Vector3 cDown = lap.center.InverseTransformPoint(lap.bottomCenter.position);
            float cBottom = -lap.center.sizeDelta.y * 0.5f, mTop = cDown.y + lap.bottomCenter.sizeDelta.y * 0.5f;
            Assert.AreEqual(0f, cDown.x, 1e-2f, "중앙 아래");
            Assert.AreEqual(lap.PanelSpacing / lap.PanelScale, cBottom - mTop, 0.5f, "여백만큼 아래");
        }

        static string StripTags(string s) => System.Text.RegularExpressions.Regex.Replace(s, "<.*?>", "");
    }
}
