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
    /// All-around monitor cockpit: UI only on the 360° monitor (3 instrument windows · 6 AR face RenderTextures) · fixed to the ship ·
    /// monitor effects · tunnel vision · AR for targets behind · VR gaze direction input → existing gaze lock · sound effects.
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
            gaze.readXrDevices = false;   // test gaze only, even with a headset connected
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
            if (scenePanels) panels = CockpitPanelsFactory.Create(rig, Vector3.zero);   // same skeleton as Tools > Create VR HUD + Lap Console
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
            Assert.IsTrue(hud.CenterDrawnOnMonitor, "central HUD = monitor front (AR front face)");
            foreach (var s in new[] { display.Left, display.Right })
            {
                Assert.IsFalse(s.texture.useMipMap, "no mipmaps");
                Assert.AreEqual(4, s.texture.antiAliasing, "MSAA 4x");
                Assert.IsTrue(s.camera.orthographic, "UI-only orthographic camera");
                Assert.AreEqual(s.texture, s.camera.targetTexture);
                Assert.AreEqual(RenderMode.ScreenSpaceCamera, s.canvas.renderMode);
                Assert.AreEqual(1 << CockpitDisplay.PanelLayer, s.camera.cullingMask, "UI camera renders only the UI layer");
            }
            Assert.AreEqual(6, display.ArTextures.Length, "6 AR cube faces");
            Assert.AreEqual(0, cam.cullingMask & (1 << CockpitDisplay.PanelLayer), "the pilot camera doesn't see the UI stage");

            // no floating panels: the only renderers visible to the pilot are the monitor (+ seat)
            foreach (var r in rig.GetComponentsInChildren<Renderer>())
                Assert.IsTrue(r.GetComponent<PanoramicMonitor>() != null, $"UI renderer outside the monitor: {r.name}");
            foreach (var c in rig.GetComponentsInChildren<Canvas>(true))   // only canvases attached to the monitor surface (gaze reticle)
            {
                var ui = c.GetComponent<MonitorUiCanvas>();
                Assert.IsNotNull(ui, $"canvas off the monitor surface: {c.name}");
                Assert.AreEqual(ui.radius, c.transform.localPosition.magnitude, 1e-3f, $"{c.name} is on the monitor surface");
            }

            // UI bound to the monitor (left · right windows · 6 AR faces) — PropertyBlock (material asset unchanged)
            var m = display.Monitor.Block;
            {
                Assert.AreEqual(0f, m.GetVector("_WindowMask").x, "center is not a window");
                Assert.AreEqual(1f, m.GetVector("_WindowMask").y);
                Assert.AreEqual(display.Left.texture, m.GetTexture("_PanelL"));
                Assert.AreEqual(display.Right.texture, m.GetTexture("_PanelR"));
                for (int i = 0; i < 6; i++) Assert.AreEqual(display.ArTextures[i], m.GetTexture(CockpitDisplay.ArTexId(i)));
                Assert.AreEqual(-18f, m.GetVector("_RectL").x, 1e-4f);
                Assert.AreEqual(18f, m.GetVector("_RectR").x, 1e-4f);
                Assert.AreEqual(1f, m.GetFloat("_WindowsOn"));
            }

            // fixed to the ship: the monitor stays when the head turns, radius 3.5 m
            Assert.AreEqual(3.5f, display.Monitor.radius, 1e-4f);
            Assert.IsTrue(display.Monitor.transform.IsChildOf(rig));
            Assert.IsFalse(display.Monitor.transform.IsChildOf(cam.transform), "must not follow the head");
            Quaternion before = display.Monitor.transform.rotation;
            Vector3 beforePos = display.Monitor.transform.position;
            cam.transform.localRotation = Quaternion.Euler(10f, 70f, 0f);
            cam.transform.localPosition = new Vector3(0.05f, 0.02f, 0f);
            yield return Frames(2);
            Assert.Less(Quaternion.Angle(before, display.Monitor.transform.rotation), 1e-3f);
            Assert.Less(Vector3.Distance(beforePos, display.Monitor.transform.position), 1e-4f);

            hud.visible = false;
            yield return null;
            Assert.AreEqual(0f, m.GetFloat("_WindowsOn"), "turning the HUD off turns off only the monitor UI");
        }

        [UnityTest]
        public IEnumerator Panic_DrivesWarnWaveAndGlitch_NoTunnelVision()
        {
            Build();
            yield return Frames(3);
            flight.SetBioState(BioState.Panic);
            yield return Frames(40);
            Assert.Greater(display.Monitor.warnWave, 0.1f, "panic → edge warning ripple");
            Assert.Greater(display.Monitor.glitch, 0f, "panic → glitch");
            Assert.IsFalse(display.Monitor.GetComponent<Renderer>().sharedMaterial.HasProperty("_Tunnel"), "no tunnel vision");

            flight.SetBioState(BioState.Calm);
            yield return Frames(80);
            Assert.AreEqual(0f, display.Monitor.glitch, 1e-4f, "panic released → glitch off");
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
            Assert.Greater(display.Monitor.Block.GetFloat(PanoramicMonitor.HitId), 0.2f, "exposed as a shader parameter (PropertyBlock)");
            yield return Frames(90);
            Assert.Less(display.Monitor.HitPulse, 0.3f, "decays");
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
            Assert.Greater(hud.ArMarkerCounts[2], 0, "missile behind → marker on the back face");
            Assert.AreEqual(0, hud.ArMarkerCounts[0], "none on the front face");
            Assert.Greater(hud.ArBearingArrows, 0, "true bearing arrow on the nose ring");
            Assert.IsNotNull(hud.ArFace(2));
        }

        [UnityTest]
        public IEnumerator Radar_360OnMonitor_Range10km()
        {
            Build();
            yield return Frames(3);
            var behind = Bot(new Vector3(0f, 0f, -3000f));     // 3 km behind (outside the camera view)
            var far = Bot(new Vector3(0f, 0f, 10600f));        // 10.6 km ahead (out of range)
            yield return Frames(5);
            Assert.AreEqual(10000f, targeting.irstRange);
            Assert.IsTrue(targeting.IsIrstTracked(behind), "all-around monitor: detects behind too");
            Assert.IsFalse(targeting.IsIrstTracked(far), "no detection beyond 10 km");
            Assert.AreEqual(10000f, ship.GetComponent<ShipWeapons>().RangeOf(Weapon.Missile), "missile lock range 10 km");
            Assert.GreaterOrEqual(cam.farClipPlane, targeting.irstRange, "enemies at the range edge are drawn too");
            Assert.AreEqual(10000f, cam.farClipPlane, "render distance 10 km (viewDistance)");
        }

        [UnityTest]
        public IEnumerator Markers_OnSphere_NotCutAtCubeSeam()
        {
            Build();
            yield return Frames(3);
            var seam = Bot(Quaternion.Euler(-10f, 45f, 0f) * Vector3.forward * 150f);   // border between the cube's front · right faces
            yield return Frames(15);
            Assert.Greater(hud.SphereMarkerCount, 0, "markers on small faces on the sphere");
            HudSphereSlot slot = null;
            for (int i = 0; i < hud.SphereMarkerCount; i++)
            {
                var s = hud.SphereSlot(i);
                if (Vector3.Angle(s.canvas.transform.position - display.Pivot.position, seam.Position - display.Pivot.position) < 0.5f) slot = s;
            }
            Assert.IsNotNull(slot, "marker on the sphere in the enemy direction");
            Assert.AreEqual(slot.radius, slot.canvas.transform.localPosition.magnitude, 1e-3f, "on the sphere");
            float d = Vector3.Distance(seam.Position, display.Pivot.position);
            Assert.AreEqual(Mathf.Min(d, hud.markerMaxDepth), slot.radius, 1f, "depth: at the target distance");
            Assert.AreEqual(slot.radius * slot.radPerUnit, slot.canvas.transform.localScale.x, 1e-4f, "apparent size unchanged");
            Assert.IsTrue(slot.Project(seam.Position, out var g));
            Assert.Less(g.magnitude, 1f, "marker center = enemy direction");
            // a point 2° to the side is offset by the angle (spherical arc length preserved)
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
            var side = Bot(Quaternion.Euler(0f, 35f, 0f) * Vector3.forward * 150f);   // outside the nose zone
            var played = new List<string>();
            ship.GetComponent<CockpitAudio>().SoundPlayed += (id, cat) => played.Add(id);
            cmd = new PilotCommand { gazeAim = true };
            yield return Frames(20, () => gaze.FeedDirection(side.Position - cam.transform.position, "xr-eye"));
            Assert.IsTrue(gaze.IsActive);
            Assert.AreEqual("xr-eye", gaze.Source);
            Assert.AreEqual(side, targeting.LockTarget, "locks the enemy in the gaze direction");
            Assert.AreEqual("gaze", targeting.LastLockSource);
            CollectionAssert.Contains(played, "lock", "existing lock sound effect");
        }

        [UnityTest]
        public IEnumerator VrHeadDirection_OutsideLockZone_AutoGazeAimWithoutButton()
        {
            Build();
            yield return Frames(3);
            Bot(new Vector3(0f, 0f, 150f));
            var side = Bot(Quaternion.Euler(0f, 35f, 0f) * Vector3.forward * 150f);   // outside the central round UI (12.4°)
            cmd = default;   // no button

            // normal while looking straight ahead (not automatic gaze aiming)
            yield return Frames(10, () => gaze.FeedDirection(ship.transform.forward, "xr-head"));
            Assert.IsFalse(gaze.AutoActive);
            Assert.IsFalse(gaze.Held);

            // head toward the enemy outside the zone → gaze reticle without a button + lock on that enemy
            yield return Frames(20, () => gaze.FeedDirection(side.Position - cam.transform.position, "xr-head"));
            Assert.Greater(gaze.OffAxisDeg, gaze.AutoEnterAngle);
            Assert.AreEqual(12.4f, gaze.AutoEnterAngle, 1e-3f, "central round UI (roll ring) radius");
            Assert.IsTrue(gaze.AutoActive, "outside the lock zone → automatic");
            Assert.IsTrue(gaze.IsActive, "gaze reticle shown");
            Assert.AreEqual(side, targeting.LockTarget, "locks the enemy being looked at");
            Assert.AreEqual("gaze", targeting.LastLockSource);
            // the reticle is on the spherical monitor surface, in the aim direction
            var view = ship.GetComponent<GazeReticleView>();
            Assert.IsNotNull(view);
            Assert.IsTrue(view.Visible, "gaze reticle on the sphere");
            Assert.AreEqual(view.Reticle.radius, view.Reticle.transform.localPosition.magnitude, 1e-3f);
            float tgtDist = Vector3.Distance(side.Position, display.Pivot.position);
            Assert.AreEqual(Mathf.Min(tgtDist, view.maxDepth), view.Reticle.radius, 1f, "depth: lock target depth");
            Assert.Less(Vector3.Angle(view.Reticle.transform.position - display.Pivot.position, gaze.AimDirection), 0.5f, "in the aim direction");

            // just inside the boundary (within the margin) it stays, sufficiently inside it releases
            float edge = gaze.AutoEnterAngle - gaze.autoHysteresisDeg * 0.5f;
            yield return Frames(3, () => gaze.FeedDirection(Quaternion.Euler(0f, edge, 0f) * ship.transform.forward, "xr-head"));
            Assert.IsTrue(gaze.AutoActive, "no flicker at the boundary");
            yield return Frames(3, () => gaze.FeedDirection(ship.transform.forward, "xr-head"));
            Assert.IsFalse(gaze.AutoActive, "released on returning to the center");
            Assert.IsFalse(gaze.IsActive);
            Assert.IsFalse(view.Visible);
        }

        [UnityTest]
        public IEnumerator CenterHud_GroundMarker_PointsAtGround()
        {
            Build(scenePanels: true);
            ship.GetComponent<Rigidbody>().isKinematic = true;
            yield return Frames(3);
            Assert.IsNotNull(panels.downMarker, "ground arrow next to the altimeter");
            Assert.AreEqual(CockpitPanelsFactory.AltDownArrowName, panels.downMarker.name);
            Assert.IsNull(panels.centerCanvas.transform.Find(CockpitPanelsFactory.DownMarkerName), "roll ring ground indicator removed");
            Vector3 Down() => panels.downMarker.localRotation * Vector3.down;

            ship.transform.rotation = Quaternion.identity;
            yield return null;
            Assert.Less(Down().y, -0.99f, "level flight → down");
            Assert.AreEqual(1f, panels.downGroup.alpha, 0.01f);

            ship.transform.rotation = Quaternion.Euler(0f, 0f, -60f);
            yield return null;
            Assert.Greater(Down().x, 0.8f, "right roll → ground to the right");

            ship.transform.rotation = Quaternion.Euler(0f, 0f, 180f);
            yield return null;
            Assert.Greater(Down().y, 0.99f, "up when inverted");

            ship.transform.rotation = Quaternion.Euler(90f, 0f, 0f);
            yield return null;
            Assert.Less(panels.downGroup.alpha, 0.05f, "fades when the direction is ambiguous");
        }

        [UnityTest]
        public IEnumerator Hmd_DownMarker_PointsAtGround()
        {
            Build();
            ship.GetComponent<Rigidbody>().isKinematic = true;
            cmd = new PilotCommand { gazeAim = true };
            yield return Frames(5, () => gaze.FeedDirection(ship.transform.forward, "xr-head"));
            var view = ship.GetComponent<GazeReticleView>();
            Assert.IsTrue(view.Visible, "HMD reticle");
            Assert.IsNotNull(view.DownMarker, "HMD ground indicator");
            Vector3 Down() => view.DownMarker.localRotation * Vector3.down;   // reticle canvas direction the indicator points to

            ship.transform.rotation = Quaternion.identity;
            yield return Frames(1, () => gaze.FeedDirection(ship.transform.forward, "xr-head"));
            Assert.Less(Down().y, -0.97f, "level flight → down");
            Assert.AreEqual(1f, view.DownGroup.alpha, 0.05f);

            ship.transform.rotation = Quaternion.Euler(0f, 0f, -60f);   // right wing down
            yield return Frames(1, () => gaze.FeedDirection(ship.transform.forward, "xr-head"));
            Assert.Greater(Down().x, 0.8f, "right roll → ground to the right");

            ship.transform.rotation = Quaternion.Euler(0f, 0f, 180f);   // inverted
            yield return Frames(1, () => gaze.FeedDirection(ship.transform.forward, "xr-head"));
            Assert.Greater(Down().y, 0.97f, "inverted → ground is up");
        }

        [UnityTest]
        public IEnumerator Hmd_AmmoBars_ShrinkInward_AndChangeColor()
        {
            Assert.AreEqual(HmdGauges.AmmoColor(1f), HmdGauges.AmmoColor(2f), "clamped");
            Color full = HmdGauges.AmmoColor(1f), empty = HmdGauges.AmmoColor(0f);
            Assert.Greater(full.b, 0.8f, "full = whitish");
            Assert.Greater(empty.r, 0.9f);
            Assert.Less(empty.g, 0.3f, "empty = red");
            Assert.Less(HmdGauges.AmmoColor(0.3f).b, full.b, "warmer as it depletes");

            Build(scenePanels: true);
            yield return Frames(5);
            Assert.AreEqual("GunHeat", panels.gunHeatFill.parent.name, "the central HUD keeps the original vertical gauges");

            // raise heat by firing, then turn on the HMD reticle and check
            var w = ship.GetComponent<ShipWeapons>();
            cmd = new PilotCommand { lockOn = true, shoot = true };   // fire without the lock button = melee attack
            for (int i = 0; i < 600 && w.GunHeat < 0.45f; i++) yield return Frames(1);
            Assert.Greater(w.GunHeat, 0.3f, "heat rises with sustained Vulcan fire");
            cmd = new PilotCommand { gazeAim = true };
            yield return Frames(3, () => gaze.FeedDirection(ship.transform.forward, "xr-head"));
            var view = ship.GetComponent<GazeReticleView>();
            Assert.IsTrue(view.Visible);
            Assert.Less(view.GunFill.parent.localPosition.x, 0f, "Vulcan = left");
            Assert.Greater(view.RifleFill.parent.localPosition.x, 0f, "railgun = right");
            Assert.AreEqual(w.GunHeat, view.GunFill.anchorMin.x, 0.08f, "the left bar's outer end moves inward");
            Assert.AreEqual(1f, view.GunFill.anchorMax.x, 0.001f, "inner end fixed");
            Assert.AreEqual(1f, view.RifleFill.anchorMax.x, 0.01f, "railgun full");
            Assert.Less(view.GunGraphic.color.b, view.RifleGraphic.color.b - 0.1f, "color changes with use");
        }

        [UnityTest]
        public IEnumerator ScenePanels_ReplaceRuntimeWindows_AndShowLiveData()
        {
            Build(scenePanels: true);
            Bot(new Vector3(0f, 30f, 150f));
            yield return Frames(10);
            Assert.AreEqual(panels, display.ScenePanels, "scene panels recognized");
            Assert.IsFalse(display.HasWindows, "with scene panels, runtime instrument windows aren't created");
            Assert.AreEqual(0f, display.Monitor.Block.GetFloat("_WindowsOn"));
            Assert.AreEqual(LapConsole.SlotCount, panels.canvases.Length, "central HUD + 5 lap console canvases (bottom center is the 3D hologram)");
            Assert.IsTrue(panels.HasCenter);
            Assert.IsFalse(hud.CenterDrawnOnMonitor, "with a scene central HUD, the runtime central HUD isn't drawn");
            var sceneMonitor = rig.GetComponentInChildren<PanoramicMonitor>();
            Assert.AreEqual(sceneMonitor, display.Monitor, "uses the scene monitor as-is");
            Assert.AreEqual(sceneMonitor.transform, display.Pivot);
            foreach (var c in panels.canvases)
            {
                Assert.AreEqual(RenderMode.WorldSpace, c.renderMode);
                Assert.IsTrue(c.transform.IsChildOf(rig), "under CockpitRig (fixed to the ship)");
                Assert.Greater(Vector3.Dot(c.transform.forward, (c.transform.position - panels.transform.position).normalized), 0.6f, "faces the pilot");
            }
            // central HUD: monitor sphere
            var cc = panels.centerCanvas;
            Assert.AreEqual(CockpitPanelsFactory.UiRadius, cc.transform.localPosition.magnitude, 1e-3f, "attached to the monitor surface");
            var cg = cc.GetComponentInChildren<Graphic>(true);
            Assert.AreEqual(MonitorUiCanvas.ShaderName, cg.material.shader.name, "spherical UI shader");
            Assert.IsNotNull(cg.GetComponent<MonitorCurveMesh>(), "curved mesh subdivision");
            Assert.AreEqual(1f, Shader.GetGlobalVector(MonitorUiCanvas.EyeId).w, "eye position in the shader");
            Assert.Less(Vector3.Distance((Vector3)Shader.GetGlobalVector(MonitorUiCanvas.EyeId), panels.transform.position), 1e-3f);
            Assert.AreEqual(0f, Mathf.DeltaAngle(0f, cc.transform.localEulerAngles.y), 0.01f, "central HUD");
            var cr = (RectTransform)cc.transform;
            float halfH = cr.sizeDelta.y * 0.5f * cr.localScale.y;
            Assert.AreEqual(40f, Mathf.Atan(halfH / CockpitPanelsFactory.UiRadius) * Mathf.Rad2Deg, 0.01f);

            // lap console: flat canvases (no spherical shader · MonitorUiCanvas), down toward the lap
            var lap = panels.GetComponentInChildren<LapConsole>();
            Assert.IsNotNull(lap);
            foreach (var s in lap.Slots)
            {
                Assert.IsNotNull(s);
                Assert.IsNull(s.GetComponent<MonitorUiCanvas>(), "the lap console isn't spherical");
                Assert.IsNull(s.GetComponentInChildren<MonitorCurveMesh>(true));
                Assert.Less(s.localPosition.y, -0.2f, "below the eyes (lap)");
                Assert.Less(s.localPosition.magnitude, 1f, "within reach");
            }
            Assert.IsNotNull(lap.center.GetComponent<GraphicRaycaster>(), "main console = interactive (raycast)");
            AssertLapLayout(lap);

                        // value hookup
            StringAssert.Contains("VULCAN", panels.weaponSystemText.text);
            StringAssert.Contains("HULL", panels.consoleStatusText.text);
            Assert.AreEqual("NO RECEIVER", StripTags(panels.eegLinkText.text));
            Assert.AreEqual("CALM", panels.bioStateText.text);
            Assert.Greater(panels.ActiveRadarBlips, 0, "IRST contact → radar display");
            Assert.Greater(panels.holoMap.ActiveBlips, 0, "500 m 3D hologram dot");
            Assert.IsNull(panels.rwrArea, "hologram sphere surface instead of the flat RWR");
            StringAssert.Contains("NO MODE CONTROLLER", panels.fbwDetailText.text, "notice when there's no FBW mode controller");
            StringAssert.StartsWith("SYS:", panels.sysText.text);
            Assert.IsNull(panels.centerCanvas.transform.Find("Crosshair/Laser1"), "no laser gauge (laser removed)");

            // pitch · heading angle gauges are drawn over 360° by the monitor shader, not the scene HUD (world-horizon fixed)
            Assert.AreEqual(0, panels.pitchTapes.Length);
            Assert.AreEqual(0, panels.headingStrips.Length);
            var mat = display.Monitor.Material;
            Assert.IsNotNull(mat);
            Assert.IsTrue(mat.HasProperty("_GaugeOn") && mat.HasProperty("_Columns") && mat.HasProperty("_BandDeg"), "360° angle gauges · vertical panel shader");
            Assert.AreEqual(1f, mat.GetFloat("_GaugeOn"));

            flight.SetBioState(BioState.Panic);
            yield return Frames(20);
            Assert.AreEqual("PANIC", panels.bioStateText.text);
            Assert.IsNull(panels.centerCanvas.transform.Find("Tunnel"), "no tunnel vision gauge");
        }

        [UnityTest]
        public IEnumerator LapConsole_InspectorTuningReflows_AndPlaceholdersReady()
        {
            Build(scenePanels: true);
            yield return Frames(3);
            var lap = panels.GetComponentInChildren<LapConsole>();
            Vector3 before = lap.outerRight.localPosition;

            // VR fine-tuning: changing values at runtime → re-laid out on the next frame
            lap.LapOffset = new Vector3(0.02f, -0.45f, 0.40f);
            lap.TiltAngle = 45f;
            lap.CurveRadius = 0.5f;
            lap.PanelSpacing = 0.02f;
            lap.Apply();
            yield return null;
            Assert.AreNotEqual(before, lap.outerRight.localPosition);
            Assert.AreEqual(lap.LapOffset.x, lap.center.localPosition.x, 1e-4f, "center panel = LapOffset");
            Assert.AreEqual(lap.LapOffset.z, lap.center.localPosition.z, 1e-4f);
            AssertLapLayout(lap);
            lap.TiltAngle = 55f;
            lap.CurveRadius = 0.8f;
            lap.PanelSpacing = 0f;
            lap.Apply();
            AssertLapLayout(lap);

            // main console: tabs · pages (room for interactive extensions)
            var screen = lap.center.GetComponent<LapConsoleScreen>();
            Assert.IsNotNull(screen);
            Assert.AreEqual(CockpitPanelsFactory.ConsolePages.Length, screen.pages.Count);
            Assert.AreEqual(0, screen.CurrentPage);
            screen.tabs[2].onClick.Invoke();   // same path as ray · touch input
            Assert.AreEqual(2, screen.CurrentPage);
            Assert.IsTrue(screen.pages[2].gameObject.activeSelf);
            Assert.IsFalse(screen.pages[0].gameObject.activeSelf);
            Assert.IsTrue(screen.tabs[2].targetGraphic.raycastTarget, "tabs are raycast targets");
            var extra = new GameObject("PageTest", typeof(RectTransform)).GetComponent<RectTransform>();
            extra.SetParent(screen.pageArea, false);
            int idx = screen.RegisterPage(extra);
            screen.ShowPage(idx);
            Assert.IsTrue(extra.gameObject.activeSelf);
            Assert.IsFalse(screen.pages[2].gameObject.activeSelf);

            // rounded panel backdrop
            var bg = lap.outerLeft.Find("Background").GetComponent<Image>();
            Assert.IsNotNull(bg.sprite, "rounded corner sprite");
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
            Assert.IsNotNull(p, "a LapPanel per panel");
            Assert.IsNotEmpty(typeof(LapPanel).GetCustomAttributes(typeof(SelectionBaseAttribute), false), "click = select the whole panel");
            var tilt = Quaternion.Euler(lap.TiltAngle, 0f, 0f);

            // 1) drag outward 10° · up 9 cm · 4 cm toward the seat → stored as angle · height · fore/aft, tilt · direction auto-aligned
            //    (turning with the rotate tool is stored as rotationOffset — checked in the rotation step below)
            float a = lap.DefaultAngles[4] + 10f;
            outer.localPosition = ArcPos(lap, a, 0.09f, -0.04f);
            lap.Apply();
            Assert.AreEqual(10f, p.angleOffset, 0.01f, "stored as an arc angle");
            Assert.AreEqual(0.09f, p.heightOffset, 1e-4f, "stored as height");
            Assert.AreEqual(-0.04f, p.depthOffset, 1e-4f, "pulled toward the seat");
            Assert.Less(Quaternion.Angle(outer.localRotation, Quaternion.Euler(0f, a, 0f) * tilt), 0.01f, "TiltAngle · facing the pilot");
            Assert.Less(Vector3.Distance(ArcPos(lap, a, 0.09f, -0.04f), outer.localPosition), 1e-4f, "exactly where it was dropped");
            // small fore/aft drift from curvature when dragging slightly sideways is absorbed by snapping
            p.ResetOffsets();
            lap.Apply();
            outer.localPosition = ArcPos(lap, lap.DefaultAngles[4] + 5f, 0f, 0.006f);
            lap.Apply();
            Assert.AreEqual(0f, p.depthOffset, "fore/aft snap");

            // 2) dropped near the default spot → magnetic snap
            outer.localPosition = ArcPos(lap, lap.DefaultAngles[4] + 0.8f, 0.005f);
            lap.Apply();
            Assert.AreEqual(0f, p.angleOffset);
            Assert.AreEqual(0f, p.heightOffset);

            // 3) snap to neighbor height: align top edge with the inner panel (square)
            float topAlign = (lap.innerRight.sizeDelta.y - outer.sizeDelta.y) * 0.5f * lap.PanelScale;
            outer.localPosition = ArcPos(lap, lap.DefaultAngles[4], topAlign + 0.006f);
            lap.Apply();
            Assert.AreEqual(topAlign, p.heightOffset, 1e-5f, "sticks to the neighbor's top edge");
            p.ResetOffsets();
            lap.Apply();

            // rotation: stored relative to the auto-aligned orientation (small angles become 0)
            var auto = outer.localRotation;
            outer.localRotation = auto * Quaternion.Euler(0f, 20f, 5f);
            lap.Apply();
            Assert.AreEqual(20f, p.rotationOffset.y, 0.02f, "turned left/right");
            Assert.AreEqual(5f, p.rotationOffset.z, 0.02f, "roll");
            Assert.Less(Quaternion.Angle(outer.localRotation, Quaternion.Euler(0f, lap.RowAngles[4], 0f) * tilt * Quaternion.Euler(0f, 20f, 5f)), 0.05f,
                "rotation kept on top of auto-alignment (pushed slightly when roll widens it)");
            outer.localPosition = ArcPos(lap, lap.DefaultAngles[4] + 6f, 0f);   // rotation kept even when moved while turned
            lap.Apply();
            Assert.AreEqual(20f, p.rotationOffset.y, 0.02f);
            outer.localRotation = outer.localRotation * Quaternion.Euler(0.5f, 0f, 0f);
            lap.Apply();
            Assert.AreEqual(0f, p.rotationOffset.x, "small rotations snap");
            p.ResetOffsets();
            lap.Apply();
            Assert.Less(Quaternion.Angle(outer.localRotation, auto), 0.01f);

            // 4) overlap prevention: pushing the inner panel toward the center is blocked, dragging the center right pushes the right panels away
            lap.innerRight.localPosition = ArcPos(lap, lap.DefaultAngles[3] - 12f, 0f);
            lap.Apply();
            Assert.AreEqual(lap.DefaultAngles[3], lap.RowAngles[3], 0.01f, "doesn't overlap the center");
            lap.innerRight.GetComponent<LapPanel>().ResetOffsets();
            lap.center.localPosition = ArcPos(lap, 12f, 0f);
            lap.Apply();
            Assert.AreEqual(12f, lap.center.GetComponent<LapPanel>().angleOffset, 0.01f);
            Assert.Greater(lap.RowAngles[3], lap.DefaultAngles[3] + 1f, "right panels pushed");
            AssertLapLayout(lap);   // still no overlap · the circle is right below the center

            // 5) 3D spherical map: free including fore/aft, pushed out when dragged into a panel
            var bottom = lap.bottomCenter.GetComponent<LapPanel>();
            float r = lap.bottomCenter.sizeDelta.y * 0.5f * lap.PanelScale;
            var cr = lap.center.localRotation;
            lap.bottomCenter.localPosition += cr * new Vector3(0.03f, -0.02f, -0.05f);   // right · down · toward the pilot
            lap.Apply();
            Assert.AreEqual(0.03f, bottom.sideOffset, 1e-4f, "left/right");
            Assert.AreEqual(-0.02f, bottom.heightOffset, 1e-4f, "height");
            Assert.AreEqual(-0.05f, bottom.depthOffset, 1e-4f, "fore/aft is free too");
            lap.bottomCenter.localPosition = lap.center.localPosition;   // to the middle of the center panel
            lap.Apply();
            Assert.GreaterOrEqual(PanelDistance(lap.center, lap.bottomCenter.localPosition, lap.PanelScale), r + lap.PanelSpacing - 1e-4f, "pushed out of the panel");
            Assert.Less((Quaternion.Inverse(cr) * (lap.bottomCenter.localPosition - lap.center.localPosition)).z, 0f, "toward the pilot");

            // 6) with followCenter off, moving the center panel leaves the spherical map in place
            bottom.ResetOffsets();
            bottom.followCenter = false;
            lap.Apply();
            var stay = lap.bottomCenter.localPosition;
            lap.center.localPosition = ArcPos(lap, 20f, 0f);
            lap.Apply();
            Assert.Less(Vector3.Distance(stay, lap.bottomCenter.localPosition), 1e-5f, "moves independently");
            bottom.followCenter = true;
            lap.Apply();
            Assert.Greater(Vector3.Distance(stay, lap.bottomCenter.localPosition), 0.01f, "follows the center again");
        }

        [UnityTest]
        public IEnumerator LapConsole_MirrorLeftToRight_ThenFitMainConsoleToGap()
        {
            Build(scenePanels: true);
            yield return Frames(2);
            var lap = panels.GetComponentInChildren<LapConsole>();
            LapPanel P(RectTransform r) => r.GetComponent<LapPanel>();
            // adjust only the left: spread outward · height · fore/aft · rotation
            P(lap.innerLeft).angleOffset = -5f;
            P(lap.outerLeft).angleOffset = -8f;
            P(lap.outerLeft).heightOffset = 0.02f;
            P(lap.outerLeft).depthOffset = -0.03f;
            P(lap.outerLeft).rotationOffset = new Vector3(4f, 6f, 2f);
            lap.Apply();
            float l0 = lap.RowAngles[0], l1 = lap.RowAngles[1];

            lap.MirrorLeftToRight();
            Assert.AreEqual(-l1, lap.RowAngles[3], 0.01f, "inner symmetric");
            Assert.AreEqual(-l0, lap.RowAngles[4], 0.01f, "outer symmetric");
            Assert.AreEqual(0.02f, P(lap.outerRight).heightOffset, 1e-6f);
            Assert.AreEqual(-0.03f, P(lap.outerRight).depthOffset, 1e-6f);
            Assert.AreEqual(new Vector3(4f, -6f, -2f), P(lap.outerRight).rotationOffset, "rotation y · z flipped");
            var mL = lap.outerLeft.localPosition;
            var mR = lap.outerRight.localPosition;
            Assert.AreEqual(mL.x, -mR.x, 1e-4f, "position mirrored");
            Assert.AreEqual(mL.y, mR.y, 1e-4f);
            Assert.AreEqual(mL.z, mR.z, 1e-4f);

            // grow the main console into the gap: side panels stay, exactly PanelSpacing to the inner panels
            var abs = (float[])lap.RowAngles.Clone();
            float k = lap.FitCenterToGap();
            Assert.Greater(k, 1.05f, "grows by the spread");
            Assert.AreEqual(k, P(lap.center).scale);
            Assert.AreEqual(lap.PanelScale * k, lap.center.localScale.x, 1e-7f, "text · gauges together");
            for (int i = 0; i < 5; i++) Assert.AreEqual(abs[i], lap.RowAngles[i], 0.01f, "side panels keep their spots");
            float before = lap.RowAngles[1];
            P(lap.center).scale = k * 1.02f;   // growing a little more pushes the inner panels = it filled exactly
            lap.Apply();
            Assert.Less(lap.RowAngles[1], before - 0.01f, "gap fully used");
            P(lap.center).scale = k;
            lap.Apply();
            Assert.Less(PanelDistance(lap.center, lap.bottomCenter.localPosition, lap.PanelScale * k) -
                        (lap.bottomCenter.sizeDelta.y * lap.PanelScale * 0.5f + lap.PanelSpacing), 1e-3f, "spherical map right below the grown console");
        }

        /// <summary>Distance from a point to the panel rectangle (m, parent coordinates).</summary>
        static float PanelDistance(RectTransform panel, Vector3 c, float scale)
        {
            Vector3 l = Quaternion.Inverse(panel.localRotation) * (c - panel.localPosition);
            float hw = panel.sizeDelta.x * scale * 0.5f, hh = panel.sizeDelta.y * scale * 0.5f;
            return (l - new Vector3(Mathf.Clamp(l.x, -hw, hw), Mathf.Clamp(l.y, -hh, hh), 0f)).magnitude;
        }

        /// <summary>Arc angle · height up the face · fore/aft perpendicular to the face (- = toward the seat) → parent coordinates.</summary>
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
            var near = Bot(new Vector3(200f, 80f, 300f));     // right, up, ahead, within 500 m
            Bot(new Vector3(0f, 0f, 1500f));                    // beyond 500 m → no dot
            yield return Frames(5);
            var holo = panels.holoMap;
            var lap = panels.GetComponentInChildren<LapConsole>();
            Assert.IsNotNull(holo);
            Assert.AreEqual(lap.bottomCenter, holo.transform, "slot below the center panel");
            Assert.IsNull(holo.GetComponent<Canvas>(), "not flat UI");
            Assert.AreEqual(2f * holo.HoloRadius, lap.bottomCenter.sizeDelta.x * lap.PanelScale, 1e-4f, "slot size = sphere diameter (layout · margins)");
            Assert.AreEqual(holo.HoloRadius, holo.Root.lossyScale.x, 1e-4f, "sphere local 1 = HoloRadius m");
            Assert.Less(Quaternion.Angle(holo.Root.rotation, ship.transform.rotation), 0.1f, "equator = ship horizontal");
            var mr = holo.Root.GetComponentInChildren<MeshRenderer>();
            Assert.AreEqual(HoloTacticalMap.ShaderName, mr.sharedMaterial.shader.name, "additive glow hologram");

            // 3D dots: ship local / MaxRange, drop-lines
            Assert.AreEqual(1, holo.ActiveBlips, "only within 500 m");
            Vector3 expect = ship.transform.InverseTransformPoint(near.Position) / holo.MaxRange;
            Assert.Less(Vector3.Distance(expect, holo.BlipLocal(0)), 1e-3f, "InverseTransformPoint / MaxRange");
            Assert.AreEqual(1, holo.DropLineCount, "a drop-line per dot");

            // RWR: emitting radar = search (orange), locked on me = red — sphere surface, threat direction
            var rgo = new GameObject("Radar");
            var rpos = new Vector3(-1500f, -300f, 200f);
            rgo.transform.SetPositionAndRotation(rpos, Quaternion.LookRotation(ship.transform.position - rpos));
            var radar = rgo.AddComponent<RadarSensor>();
            radar.faction = Faction.Enemy;
            radar.search = false;
            radar.ReseedForTest(7);
            yield return Frames(2);
            Vector3 dir = ship.transform.InverseTransformDirection(radar.Origin - ship.transform.position).normalized;
            Assert.Less(RwrIndex(holo, dir), 0, "unknown until it detects me, even while emitting");
            var shipT = ship.GetComponent<Targetable>();
            radar.Scan();
            Assume.That(RwrSymbols.Detects(radar, shipT), "radar detection (environment dependent)");
            yield return Frames(2);
            int k = RwrIndex(holo, dir);
            Assert.GreaterOrEqual(k, 0, "RWR marker in the direction of the radar that detected me");
            Assert.AreEqual(1f, holo.RwrLocal(k).magnitude, 1e-3f, "sphere surface");
            Assert.AreEqual(HoloTacticalMap.RwrLevel.Search, holo.RwrLevelAt(k), "search = orange");
            Assume.That(radar.Lock(ship.GetComponent<Targetable>()), "radar lock (environment dependent)");
            yield return Frames(2);
            k = RwrIndex(holo, dir);
            Assert.GreaterOrEqual(k, 0);
            Assert.AreEqual(HoloTacticalMap.RwrLevel.Lock, holo.RwrLevelAt(k), "lock = red");

            // pool reuse: hidden (not destroyed) when a dot disappears, same object when it reappears
            var blip0 = holo.Root.GetComponentsInChildren<MeshRenderer>(true);
            int before = blip0.Length;
            Object.Destroy(near.gameObject);
            Object.Destroy(rgo);
            yield return Frames(2);
            Assert.AreEqual(0, holo.ActiveBlips);
            Assert.AreEqual(0, holo.DropLineCount);
            Assert.AreEqual(before, holo.Root.GetComponentsInChildren<MeshRenderer>(true).Length, "pool: object count unchanged");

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
        /// Lap console layout check: ratios · tilt · arc · no overlap between panels (angular spans around the arc axis are separated + margin).
        /// </summary>
        static void AssertLapLayout(LapConsole lap)
        {
            float Ratio(RectTransform r) => r.sizeDelta.x / r.sizeDelta.y;
            Assert.AreEqual(1.6f, Ratio(lap.outerLeft), 0.05f, "outer 1.6:1");
            Assert.AreEqual(1.6f, Ratio(lap.outerRight), 0.05f);
            Assert.AreEqual(1f, Ratio(lap.innerLeft), 1e-3f, "inner 1:1");
            Assert.AreEqual(1f, Ratio(lap.innerRight), 1e-3f);
            Assert.AreEqual(2f / 3f, Ratio(lap.center), 1e-3f, "center 2:3");
            Assert.AreEqual(1f, Ratio(lap.bottomCenter), 1e-3f, "circle");

            var root = lap.transform.parent;   // eye
            Vector3 axis = lap.ArcCenterLocal;
            var row = lap.Row;
            var lo = new float[row.Length];
            var hi = new float[row.Length];
            var corners = new Vector3[4];
            for (int i = 0; i < row.Length; i++)
            {
                // tilt: top of the screen leans back by TiltAngle (from vertical)
                Vector3 up = root.InverseTransformDirection(row[i].up);
                Assert.AreEqual(lap.TiltAngle, Mathf.Acos(Mathf.Clamp(up.y, -1f, 1f)) * Mathf.Rad2Deg, 0.05f, "TiltAngle");
                // same height (vertical centers aligned), on the arc
                Assert.AreEqual(lap.LapOffset.y, row[i].localPosition.y, 1e-4f, "vertical centers aligned");
                var flat = row[i].localPosition - axis;
                flat.y = 0f;
                Assert.AreEqual(lap.CurveRadius, flat.magnitude, 1e-4f, "arc radius");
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
                if (i > 0) Assert.Greater(row[i].localPosition.x, row[i - 1].localPosition.x, "left → right");
            }
            for (int i = 1; i < row.Length; i++)
            {
                // flat panels are convex → if angular spans around the axis don't overlap, the panels don't either
                float gapRad = lo[i] - hi[i - 1];
                Assert.Greater(gapRad, -1e-5f, $"{row[i - 1].name} ↔ {row[i].name} overlap");   // PanelSpacing 0 = touching exactly (not an overlap)
                float rMin = lap.CurveRadius - Mathf.Max(row[i].sizeDelta.y, row[i - 1].sizeDelta.y) * lap.PanelScale * 0.5f * Mathf.Sin(lap.TiltAngle * Mathf.Deg2Rad);
                Assert.GreaterOrEqual(gapRad * rMin, lap.PanelSpacing * 0.95f, "margin");
            }
            // circle: same plane as the center panel, right below · by the margin
            Assert.Less(Quaternion.Angle(lap.center.localRotation, lap.bottomCenter.localRotation), 0.01f, "same plane as the center");
            Vector3 cDown = lap.center.InverseTransformPoint(lap.bottomCenter.position);
            float cBottom = -lap.center.sizeDelta.y * 0.5f, mTop = cDown.y + lap.bottomCenter.sizeDelta.y * 0.5f;
            Assert.AreEqual(0f, cDown.x, 1e-2f, "below the center");
            Assert.AreEqual(lap.PanelSpacing / lap.PanelScale, cBottom - mTop, 0.5f, "below by the margin");
        }

        static string StripTags(string s) => System.Text.RegularExpressions.Regex.Replace(s, "<.*?>", "");
    }
}
