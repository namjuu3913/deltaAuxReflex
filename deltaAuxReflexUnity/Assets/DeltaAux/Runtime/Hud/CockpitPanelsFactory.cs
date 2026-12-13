using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace DeltaAux.Hud
{
    /// <summary>
    /// Builds the cockpit UI as scene objects (shared by the editor menu Tools > Create VR HUD + Lap Console · scene builder · tests).
    /// The results are plain scene objects, so they can be moved and edited with the mouse in the Scene view:
    ///   · PanoramicMonitor — 3.5 m radius 360° monitor (visible in the editor too, look comes from the material)
    ///   · VR HUD Panels    — UI root (origin = pilot eye), value hookup in CockpitPanels
    ///       Center HUD    monitor front 0°, 0° — the Godot central HUD at the same size: canvas 1920 × 1080 units, 1 unit = 1 Godot px
    ///                     (attached to the sphere with MonitorUiCanvas + MonitorUI shader. Pitch tape · heading rail are drawn by the monitor shader)
    ///       Lap Console   6-section curved lap console (arc layout by LapConsole — flat world canvases, default UI shader)
    ///         OuterLeft  Brainwave    1.6:1  EEG 4CH · link · brainwave state
    ///         InnerLeft  AiFbw        1:1    LAYA OVERRIDE · FBW mode · assist layer L1~L3
    ///         Center     MainConsole  2:3    THRUST · STATUS · interactive pages (tabs) — LapConsoleScreen, GraphicRaycaster
    ///         BottomCenter HoloMap    sphere 4 km 3D spherical hologram map + RWR (blue additive glow) — HoloTacticalMap
    ///         InnerRight Map          1:1    full terrain map (north up, baked from Terrain at runtime — CockpitPanels) · radar if no terrain
    ///         OuterRight Weapons      1.6:1  WEAPON SYSTEM
    /// 360° target markers (AR) are drawn on the monitor at runtime.
    /// </summary>
    public static class CockpitPanelsFactory
    {
        public const string RootName = "VR HUD Panels";
        public const string LapRootName = "Lap Console";
        public const string MonitorName = "PanoramicMonitor";
        public const float MonitorRadius = 3.5f, UiRadius = 3.4f;
        /// <summary>Additional canvas on the monitor (Tools > Add Monitor UI Canvas): horizontal angle (°) · canvas width (units).</summary>
        public const float PanelDeg = 16f, CanvasWidth = 1000f;
        /// <summary>Canvas scale on the monitor (m/unit) — based on spherical arc length.</summary>
        public static float PanelScale => UiRadius * PanelDeg * Mathf.Deg2Rad / CanvasWidth;
        /// <summary>Central HUD: Godot screen 1920 × 1080 px, 80° vertical.</summary>
        public const float CenterW = 1920f, CenterH = 1080f, CenterFovDeg = 80f;
        /// <summary>Godot hud_center: pitch tape 0.0085h/°, heading rail 0.0115h/°.</summary>
        public const float PitchUnitsPerDeg = 0.0085f * CenterH, HeadingUnitsPerDeg = 0.0115f * CenterH;

        /// <summary>Lap console canvas sizes (units · LapConsole.PanelScale m/unit, default 0.2 mm): outer 1.6:1 · inner 1:1 · center 2:3 · circle diameter.</summary>
        public static readonly Vector2 OuterSize = new Vector2(880f, 550f), InnerSize = new Vector2(760f, 760f), MainSize = new Vector2(760f, 1140f);
        public const float PanelCorner = 44f;

        static readonly Color Bg = new Color(0.02f, 0.03f, 0.05f, 0.35f), Border = new Color(0.94f, 0.97f, 1f, 0.45f),
            Primary = new Color(0.94f, 0.97f, 1f, 0.62f), DimC = new Color(0.92f, 0.95f, 1f, 0.4f), Track = new Color(1f, 1f, 1f, 0.14f),
            White = new Color(1f, 1f, 1f, 0.85f), Horizon = new Color(0.7f, 1f, 0.82f, 0.8f), Focus = new Color(0.65f, 0.85f, 1f, 0.9f),
            Red = new Color(1f, 0.2f, 0.2f, 0.95f), Warn = new Color(1f, 0.82f, 0.25f, 0.85f), GreenBio = new Color(0.6f, 1f, 0.72f, 0.9f),
            FillC = new Color(0.02f, 0.03f, 0.05f, 0.35f),
            PanelFill = new Color(0.02f, 0.03f, 0.05f, 0.62f), PanelEdge = new Color(0.94f, 0.97f, 1f, 0.35f),
            Divider = new Color(1f, 1f, 1f, 0.12f), Inset = new Color(0f, 0f, 0f, 0.22f), Cyan = new Color(0.55f, 0.95f, 1f, 0.9f);

        static Font font;

        /// <summary>
        /// Builds the monitor (if missing) · central HUD · lap console under rig, hooks the elements to CockpitPanels and returns it.
        /// monitorMaterial: monitor material. uiMaterial: central HUD spherical UI material · holoMaterial: 3D hologram material (empty = temporary).
        /// </summary>
        public static CockpitPanels Create(Transform rig, Vector3 eyeOffset, Material monitorMaterial = null, bool withMonitor = true,
            Material uiMaterial = null, Material holoMaterial = null)
        {
            if (uiMaterial == null) uiMaterial = MonitorUiCanvas.CreateTempMaterial();
            font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            if (withMonitor && rig.GetComponentInChildren<PanoramicMonitor>(true) == null) CreateMonitor(rig, eyeOffset, monitorMaterial);

            var root = new GameObject(RootName).transform;
            root.gameObject.layer = rig.gameObject.layer;
            root.SetParent(rig, false);
            root.localPosition = eyeOffset;
            var p = root.gameObject.AddComponent<CockpitPanels>();
            p.pitchUnitsPerDeg = PitchUnitsPerDeg;
            p.headingUnitsPerDeg = HeadingUnitsPerDeg;

            float centerScale = 2f * UiRadius * Mathf.Tan(CenterFovDeg * 0.5f * Mathf.Deg2Rad) / CenterH;
            var c = AddCanvas(root, "Center HUD", 0f, 0f, new Vector2(CenterW, CenterH), centerScale, false, uiMaterial);
            p.centerCanvas = c.GetComponent<Canvas>();
            BuildCenter(c, p);
            c.GetComponent<MonitorUiCanvas>().Conform();

            var lap = BuildLapConsole(p, holoMaterial);
            var list = new List<Canvas> { p.centerCanvas };
            list.AddRange(LapCanvases(lap));
            p.canvases = list.ToArray();
            return p;
        }

        /// <summary>360° monitor scene object.</summary>
        public static PanoramicMonitor CreateMonitor(Transform rig, Vector3 eyeOffset, Material material)
        {
            var go = new GameObject(MonitorName, typeof(MeshFilter), typeof(MeshRenderer));
            go.layer = rig.gameObject.layer;
            go.SetActive(false);
            go.transform.SetParent(rig, false);
            go.transform.localPosition = eyeOffset;
            var m = go.AddComponent<PanoramicMonitor>();
            m.radius = MonitorRadius;
            m.material = material;
            go.SetActive(true);
            return m;
        }

        /// <summary>
        /// One empty UI canvas on the monitor (Tools > Add Monitor UI Canvas). size = canvas units, scale = m/unit.
        /// With background, a translucent backdrop + border.
        /// </summary>
        public static RectTransform AddCanvas(Transform root, string name, float yaw, float pitch, Vector2 size, float scale, bool background,
            Material uiMaterial = null)
        {
            font ??= Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            var go = new GameObject(name, typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler));
            go.layer = root.gameObject.layer;
            var rt = (RectTransform)go.transform;
            rt.SetParent(root, false);
            rt.localScale = Vector3.one * scale;
            rt.sizeDelta = size;
            go.GetComponent<Canvas>().renderMode = RenderMode.WorldSpace;
            go.GetComponent<CanvasScaler>().dynamicPixelsPerUnit = 4f;   // text sharpness
            var snap = go.AddComponent<MonitorUiCanvas>();
            snap.radius = UiRadius;
            snap.yawDeg = yaw;
            snap.pitchDeg = pitch;
            snap.uiMaterial = uiMaterial;
            snap.Apply();
            if (background)
            {
                var bg = Box("Background", rt, Vector2.zero, size, Bg);
                Outlined(bg, Border, 3f);
            }
            snap.Conform();
            return rt;
        }

        // ─────────────────────────────────────────────
        //  Shared pieces
        // ─────────────────────────────────────────────
        static RectTransform Node(string name, Transform parent, Vector2 pos, Vector2 size)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.layer = parent.gameObject.layer;
            var rt = (RectTransform)go.transform;
            rt.SetParent(parent, false);
            rt.anchoredPosition = pos;
            rt.sizeDelta = size;
            return rt;
        }

        static Image Box(string name, Transform parent, Vector2 pos, Vector2 size, Color col, Sprite sprite = null)
        {
            var rt = Node(name, parent, pos, size);
            var img = rt.gameObject.AddComponent<Image>();
            img.color = col;
            img.sprite = sprite;
            img.raycastTarget = false;
            return img;
        }

        /// <summary>Line segment a → b (thickness w).</summary>
        static Image Line(string name, Transform parent, Vector2 a, Vector2 b, float w, Color col)
        {
            Vector2 d = b - a;
            var img = Box(name, parent, (a + b) * 0.5f, new Vector2(d.magnitude, w), col);
            img.rectTransform.localRotation = Quaternion.Euler(0f, 0f, Mathf.Atan2(d.y, d.x) * Mathf.Rad2Deg);
            return img;
        }

        static void Outlined(Graphic g, Color col, float w)
        {
            var o = g.gameObject.AddComponent<Outline>();
            o.effectColor = col;
            o.effectDistance = new Vector2(w, -w);
        }

        static Text Label(string name, Transform parent, Vector2 pos, string text, int size, Color col,
            TextAnchor anchor = TextAnchor.MiddleCenter, float width = 400f)
        {
            var rt = Node(name, parent, pos, new Vector2(width, size * 1.5f));
            var t = rt.gameObject.AddComponent<Text>();
            t.font = font;
            t.text = text;
            t.fontSize = size;
            t.color = col;
            t.alignment = anchor;
            t.supportRichText = true;
            t.raycastTarget = false;
            t.horizontalOverflow = HorizontalWrapMode.Overflow;
            t.verticalOverflow = VerticalWrapMode.Overflow;
            var sh = rt.gameObject.AddComponent<Outline>();
            sh.effectColor = new Color(0f, 0f, 0f, 0.55f);
            sh.effectDistance = new Vector2(1.2f, -1.2f);
            return t;
        }

        /// <summary>Horizontal gauge: background track + "Fill" (anchorMax.x = value).</summary>
        static RectTransform GaugeH(string name, Transform parent, Vector2 pos, Vector2 size, Color col, float initial = 0.6f)
        {
            var track = Box(name, parent, pos, size, Track);
            var fill = Box("Fill", track.transform, Vector2.zero, Vector2.zero, col).rectTransform;
            fill.anchorMin = Vector2.zero;
            fill.anchorMax = new Vector2(initial, 1f);
            fill.pivot = new Vector2(0f, 0.5f);
            fill.offsetMin = fill.offsetMax = Vector2.zero;
            return fill;
        }

        /// <summary>Vertical gauge: background track + "Fill" (bottom to top, anchorMax.y = value).</summary>
        static RectTransform GaugeV(string name, Transform parent, Vector2 pos, Vector2 size, Color col, float initial = 0.6f)
        {
            var track = Box(name, parent, pos, size, Track);
            var fill = Box("Fill", track.transform, Vector2.zero, Vector2.zero, col).rectTransform;
            fill.anchorMin = Vector2.zero;
            fill.anchorMax = new Vector2(1f, initial);
            fill.pivot = new Vector2(0.5f, 0f);
            fill.offsetMin = fill.offsetMax = Vector2.zero;
            return fill;
        }

        /// <summary>Coordinates inside an area: x from the left, y from the top → relative to the area center.</summary>
        static Vector2 In(RectTransform sec, float x, float y) => new Vector2(-sec.sizeDelta.x * 0.5f + x, sec.sizeDelta.y * 0.5f - y);

        /// <summary>Crosshair unit u (central HUD canvas units) — same formula as BuildCenter.</summary>
        public static float CrosshairUnit => 0.215f * CenterH * 0.6f * 0.4f / 0.3f;

        /// <summary>Names that Tools > Restore Center HUD Gauges removes from the crosshair and recreates as vertical gauges (including the short-lived horizontal ammo bars — now on the HMD).</summary>
        public static readonly string[] CenterWeaponGaugeNames = { "GunHeat", "RifleAmmo", "GunBar", "RifleBar", "GunLabel", "RifleLabel" };
        /// <summary>Removed central HUD element (tunnel vision gauge) — Tools > Update Center HUD deletes it from old scenes.</summary>
        public static readonly string[] RemovedCenterNames = { "TunnelLabel", "Tunnel" };
        /// <summary>Crosshair gauge of a removed weapon (laser 3 shots) — the same menu deletes it from old scenes.</summary>
        public static readonly string[] RemovedCrosshairNames = { "Laser1", "Laser2", "Laser3" };
        /// <summary>Name of the old ground indicator outside the roll ring (Tools > Update Center HUD deletes it from old scenes — now an arrow next to the altimeter).</summary>
        public const string DownMarkerName = "DownMarker";
        /// <summary>Name of the ground direction arrow left of the altimeter (below the crosshair; Tools > Update Center HUD deletes and recreates it).</summary>
        public const string AltDownArrowName = "AltDownArrow";
        /// <summary>Roll ring radius (central HUD canvas units) — same formula as BuildCenter.</summary>
        public static float RollRingRadius => 0.215f * CenterH * 0.6f;

        // arrow dimensions next to the altimeter (multiples of crosshair unit u — same as the TacticalHud runtime HUD)
        public const float AltArrowX = -0.52f, AltArrowHalf = 0.04f, AltArrowHead = 0.028f;

        /// <summary>
        /// Small ground direction arrow left of the altimeter (orange, HmdGauges.Ground): the arrow tip is the real gravity direction (points up when inverted).
        /// Rotated every frame by CockpitPanels — fades when the direction is ambiguous (nose vertical). The HMD ground indicator is separate (GazeReticleView).
        /// </summary>
        public static GameObject BuildAltDownArrow(RectTransform cross, CockpitPanels p, float u)
        {
            float half = AltArrowHalf * u, head = AltArrowHead * u;
            var root = Node(AltDownArrowName, cross, new Vector2(AltArrowX * u, 0.05f * u + 6f), new Vector2(half * 2.4f, half * 2.4f));
            var group = root.gameObject.AddComponent<CanvasGroup>();
            group.interactable = group.blocksRaycasts = false;
            Line("Shaft", root, new Vector2(0f, half), new Vector2(0f, -half), 2.5f, HmdGauges.Ground);
            Line("HeadL", root, new Vector2(-head, -half + head), new Vector2(0f, -half), 2.5f, HmdGauges.Ground);
            Line("HeadR", root, new Vector2(head, -half + head), new Vector2(0f, -half), 2.5f, HmdGauges.Ground);
            p.downMarker = root;
            p.downGroup = group;
            return root.gameObject;
        }

        /// <summary>Vertical gauges below the crosshair: Vulcan heat (left) · rifle ammo (right) (original central HUD).</summary>
        public static List<GameObject> BuildWeaponGauges(RectTransform cross, CockpitPanels p, float u)
        {
            float y0 = 0.16f * u, y1 = 0.5f * u, gw = 0.036f * u;
            p.gunHeatFill = GaugeV("GunHeat", cross, new Vector2(-0.055f * u, -(y0 + y1) * 0.5f), new Vector2(gw, y1 - y0), White, 1f);
            p.gunHeatGraphic = p.gunHeatFill.GetComponent<Graphic>();
            p.rifleAmmoFill = GaugeV("RifleAmmo", cross, new Vector2(0.055f * u, -(y0 + y1) * 0.5f), new Vector2(gw, y1 - y0), White, 1f);
            p.rifleAmmoGraphic = p.rifleAmmoFill.GetComponent<Graphic>();
            return new List<GameObject> { p.gunHeatFill.parent.gameObject, p.rifleAmmoFill.parent.gameObject };
        }

        // ─────────────────────────────────────────────
        //  Central HUD (same dimensions as Godot hud_center.gd — 1 unit = 1 Godot px, screen height 1080)
        // ─────────────────────────────────────────────
        static void BuildCenter(RectTransform cv, CockpitPanels p)
        {
            const float h = CenterH;
            float ringR = 0.215f * h * 0.6f;      // ringRadius × ringScale
            float u = ringR * 0.4f / 0.3f;        // crosshairScale
            const float lw = 2f;

            // pitch tape 2 rows · heading rail 1 row are drawn by the monitor shader in the classic style (world-horizon fixed — Angle Gauges in PanoramicMonitor.mat)
            p.pitchTapes = new RectTransform[0];
            p.headingStrips = new RectTransform[0];

            // roll ring (rotates with roll, green = level)
            var ring = Node("RollRing", cv, Vector2.zero, new Vector2(ringR * 2f, ringR * 2f));
            foreach (float s in new[] { -1f, 1f })
                for (int i = -5; i <= 5; i++)
                {
                    float a = i * 12f * Mathf.Deg2Rad;
                    var dir = new Vector2(Mathf.Cos(a) * s, Mathf.Sin(a));
                    bool longT = i % 2 == 0 && Mathf.Abs(i) < 5;
                    float r0 = i == 0 ? ringR * 0.82f : ringR * (longT ? 0.88f : 0.93f);
                    Color col = i == 0 ? Horizon : longT ? new Color(Primary.r, Primary.g, Primary.b, 0.31f) : new Color(DimC.r, DimC.g, DimC.b, 0.2f);
                    Line($"Tick{(s < 0 ? "L" : "R")}{i}", ring, dir * r0, dir * ringR, i == 0 ? lw + 1f : longT ? lw : lw * 0.75f, col);
                }
            p.rollRing = ring;

            // integrated instrument crosshair
            float gap = 0.067f * u, arm = 0.56f * u, cap = 0.03f * u;
            var cross = Node("Crosshair", cv, Vector2.zero, new Vector2(arm * 2f, arm * 2f));
            foreach (float s in new[] { -1f, 1f })
            {
                Line(s < 0 ? "ArmL" : "ArmR", cross, new Vector2(gap * s, 0f), new Vector2(arm * s, 0f), lw, White);
                Line(s < 0 ? "CapL" : "CapR", cross, new Vector2(arm * s, -cap), new Vector2(arm * s, cap), lw, White);
            }
            Line("Up", cross, new Vector2(0f, gap), new Vector2(0f, 0.19f * u), lw, White);
            p.aiLine = Line("AiLine", cross, new Vector2(0f, -gap), new Vector2(0f, -0.8f * u), lw, White);
            p.altText = Label("Altitude", cross, new Vector2(-0.36f * u, 0.05f * u + 6f), "----", 12, White, TextAnchor.MiddleCenter, 80f);
            BuildAltDownArrow(cross, p, u);
            p.speedText = Label("Speed", cross, new Vector2(0.45f * u, 0.05f * u + 6f), "0", 12, White, TextAnchor.MiddleCenter, 80f);
            p.maxText = Label("MaxSpeed", cross, new Vector2(0.45f * u, -0.12f * u - 6f), "MAX 0", 10, DimC, TextAnchor.MiddleCenter, 100f);

            // 6 missile slots (below the horizontal line, 3 left · 3 right)
            float sz = 0.046f * u, sgap = 0.03f * u, sy = -(0.025f * u + sz * 0.5f), sOuter = 0.54f * u;
            var slots = new List<Image>();
            for (int i = 0; i < 6; i++)
            {
                int k = i % 3;
                float x0 = i < 3 ? -sOuter + k * (sz + sgap) : sOuter - sz - (2 - k) * (sz + sgap);
                var s = Box($"MissileSlot{i + 1}", cross, new Vector2(x0 + sz * 0.5f, sy), new Vector2(sz, sz), White);
                Outlined(s, White, 1f);
                slots.Add(s);
            }
            p.missileSlots = slots.ToArray();
            BuildWeaponGauges(cross, p, u);

            // SYS · top hexagon (frame) · missile warning · tunnel vision
            float sysY = Mathf.Max(ringR, 0.8f * u) + 0.08f * ringR + 13f;
            p.sysText = Label("Sys", cv, new Vector2(0f, -sysY), "SYS: STANDBY", 13, White, TextAnchor.MiddleCenter, 700f);
            float topY = 0.274f * h;
            var hexC = Box("TopCenterHex", cv, new Vector2(0f, topY), new Vector2(0.024f * h, 0.024f * h), FillC);
            hexC.rectTransform.localRotation = Quaternion.Euler(0f, 0f, 45f);
            Outlined(hexC, Primary, lw);
            foreach (float s in new[] { -1f, 1f })
            {
                var hx = Box(s < 0 ? "TopHexL" : "TopHexR", cv, new Vector2(0.131f * h * s, topY), new Vector2(0.047f * h, 0.047f * h), FillC);
                hx.rectTransform.localRotation = Quaternion.Euler(0f, 0f, 45f);
                Outlined(hx, Primary, lw);
                var pent = Box(s < 0 ? "TopPentL" : "TopPentR", cv, new Vector2(0.21f * h * s, topY), new Vector2(0.076f * h, 0.073f * h), FillC);
                Outlined(pent, Primary, lw);
            }
            p.missileWarningText = Label("MissileWarning", cv, new Vector2(0f, h * 0.5f - 88f), "!! MISSILE WARNING !!", 22, Red, TextAnchor.MiddleCenter, 700f);
            p.missileWarningText.enabled = false;
            float ty = -sysY - 30f, tx = 0.13f * h;   // right below SYS (above the instrument row)
            p.gText = Label("GLoad", cv, new Vector2(tx + 6f + 50f, ty), "G 0.0", 10, DimC, TextAnchor.MiddleLeft, 100f);
        }

        // ═════════════════════════════════════════════
        //  Lap console (6 sections on the lap) — canvas coordinates: origin = panel center, In(rt, x, y) = relative to the top left
        // ═════════════════════════════════════════════

        /// <summary>
        /// Builds the lap console (6 panels + LapConsole layout) under the CockpitPanels root and fills the value hookup fields.
        /// Tools > Rebuild Lap Console uses this too (central HUD untouched).
        /// </summary>
        public static LapConsole BuildLapConsole(CockpitPanels p, Material holoMaterial = null)
        {
            font ??= Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            var go = new GameObject(LapRootName);
            go.layer = p.gameObject.layer;
            go.transform.SetParent(p.transform, false);
            var lap = go.AddComponent<LapConsole>();
            var t = go.transform;
            lap.outerLeft = BuildBrainwave(t, p);
            lap.innerLeft = BuildAiFbw(t, p);
            lap.center = BuildMainConsole(t, p);
            lap.bottomCenter = BuildHoloMap(t, p, holoMaterial);
            lap.innerRight = BuildRadar(t, p);
            lap.outerRight = BuildWeapons(t, p);
            lap.Apply();
            return lap;
        }

        /// <summary>Canvases of the lap console slots (OuterLeft → OuterRight — the hologram slot is not a canvas).</summary>
        public static Canvas[] LapCanvases(LapConsole lap)
        {
            var list = new List<Canvas>();
            foreach (var s in lap.Slots)
                if (s != null && s.TryGetComponent<Canvas>(out var c)) list.Add(c);
            return list.ToArray();
        }

        /// <summary>Rounded translucent dark panel canvas (flat world canvas + backdrop + border). interactive adds a GraphicRaycaster.</summary>
        static RectTransform LapCanvas(Transform parent, string name, Vector2 size, bool circleShape, bool interactive = false)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler));
            go.layer = parent.gameObject.layer;
            var rt = (RectTransform)go.transform;
            rt.SetParent(parent, false);
            rt.sizeDelta = size;
            go.GetComponent<Canvas>().renderMode = RenderMode.WorldSpace;
            go.GetComponent<CanvasScaler>().dynamicPixelsPerUnit = 3f;   // text sharpness
            if (interactive) go.AddComponent<GraphicRaycaster>();
            var shape = circleShape ? RoundedPanel.Shape.Circle : RoundedPanel.Shape.RoundedRect;
            Rounded(Box("Background", rt, Vector2.zero, size, PanelFill), shape, false);
            Rounded(Box("Border", rt, Vector2.zero, size, PanelEdge), shape, true);
            return rt;
        }

        static Image Rounded(Image img, RoundedPanel.Shape shape, bool border, float corner = PanelCorner)
        {
            var rp = img.gameObject.AddComponent<RoundedPanel>();
            rp.shape = shape;
            rp.border = border;
            rp.cornerRadius = corner;
            rp.Refresh();
            return img;
        }

        /// <summary>Text anchored at left edge x · vertical center y (from the top).</summary>
        static Text LeftLabel(string name, RectTransform rt, float x, float y, string text, int size, Color col, float width)
            => Label(name, rt, In(rt, x + width * 0.5f, y), text, size, col, TextAnchor.MiddleLeft, width);

        /// <summary>Text anchored at right edge x.</summary>
        static Text RightLabel(string name, RectTransform rt, float right, float y, string text, int size, Color col, float width)
            => Label(name, rt, In(rt, right - width * 0.5f, y), text, size, col, TextAnchor.MiddleRight, width);

        /// <summary>Panel title + divider.</summary>
        static Text PanelTitle(RectTransform rt, string title, float y = 42f)
        {
            float w = rt.sizeDelta.x;
            Box("TitleDivider", rt, In(rt, w * 0.5f, y + 32f), new Vector2(w - 48f, 2f), Divider);
            return LeftLabel("Title", rt, 30f, y, title, 28, White, w - 60f);
        }

        static void HDivider(RectTransform rt, float y) => Box("Divider", rt, In(rt, rt.sizeDelta.x * 0.5f, y), new Vector2(rt.sizeDelta.x - 48f, 2f), Divider);

        /// <summary>Multi-line body at top left (x, top) · size w × h.</summary>
        static Text BodyAt(RectTransform rt, float x, float top, float w, float h, int size)
        {
            var t = Label("Body", rt, Vector2.zero, "", size, White, TextAnchor.UpperLeft, w);
            t.horizontalOverflow = HorizontalWrapMode.Wrap;
            t.lineSpacing = 1.15f;
            var bt = t.rectTransform;
            bt.pivot = new Vector2(0f, 1f);
            bt.sizeDelta = new Vector2(w, h);
            bt.anchoredPosition = In(rt, x, top);
            return t;
        }

        /// <summary>Round indicator light + name.</summary>
        static Image Lamp(string name, RectTransform rt, float cx, float cy, Vector2 size, string text, int fontSize)
        {
            var lamp = Rounded(Box(name, rt, In(rt, cx, cy), size, Track), RoundedPanel.Shape.RoundedRect, false, 12f);
            Label("Name", lamp.transform, Vector2.zero, text, fontSize, White);
            return lamp;
        }

        // ── 1. OuterLeft: brainwave state (EEG 4CH · link · BCI state) ──
        static RectTransform BuildBrainwave(Transform parent, CockpitPanels p)
        {
            var cv = LapCanvas(parent, "OuterLeft Brainwave", OuterSize, false);
            float w = OuterSize.x;
            PanelTitle(cv, "EEG 4CH");
            p.eegLinkText = RightLabel("Link", cv, w - 30f, 42f, "LINK OFF", 24, White, 320f);
            string[] ch = { "PANIC", "RELAX", "LOAD", "READY" };
            Color[] cc = { Red, GreenBio, Focus, Warn };
            p.eegFills = new RectTransform[4];
            p.eegValues = new Text[4];
            for (int i = 0; i < 4; i++)
            {
                float y = 115f + i * 62f;
                LeftLabel($"{ch[i]}Label", cv, 30f, y, ch[i], 24, White, 140f);
                p.eegFills[i] = GaugeH($"{ch[i]}Bar", cv, In(cv, 190f + 255f, y), new Vector2(510f, 18f), cc[i], 0f);
                p.eegValues[i] = RightLabel($"{ch[i]}Value", cv, w - 30f, y, "--", 24, White, 130f);
            }
            HDivider(cv, 375f);
            LeftLabel("BrainwaveLabel", cv, 30f, 410f, "BCI STATE", 22, DimC, 300f);
            p.bioStateText = Label("BioState", cv, In(cv, w * 0.5f, 465f), "CALM", 64, GreenBio, TextAnchor.MiddleCenter, w - 60f);
            return cv;
        }

        // ── 2. InnerLeft: AI status · fly-by-wire ──
        static RectTransform BuildAiFbw(Transform parent, CockpitPanels p)
        {
            var cv = LapCanvas(parent, "InnerLeft AiFbw", InnerSize, false);
            float w = InnerSize.x, r = w - 30f;
            PanelTitle(cv, "LAYA OVERRIDE");
            p.aiStateText = RightLabel("AiState", cv, r, 42f, "AUTO", 28, White, 300f);

            LeftLabel("AuthLabel", cv, 30f, 112f, "AUTH", 24, White, 100f);
            p.authorityFill = GaugeH("AuthorityBar", cv, In(cv, 140f + 215f, 112f), new Vector2(430f, 20f), Cyan, 0f);
            var cap = Box("Cap", p.authorityFill.parent, Vector2.zero, new Vector2(4f, 34f), Warn).rectTransform;
            cap.anchorMin = cap.anchorMax = new Vector2(0.6f, 0.5f);
            cap.anchoredPosition = Vector2.zero;
            p.authorityCap = cap;
            p.authorityValue = RightLabel("AuthValue", cv, r, 112f, "0%", 24, White, 130f);

            string[] names = { "L1 EEG", "L2 LATCH", "L3 SOFT", "L4 FREEZE" };
            var lamps = new Image[4];
            float lw = (w - 60f - 3f * 12f) / 4f;
            for (int i = 0; i < 4; i++) lamps[i] = Lamp($"Lamp{i + 1}", cv, 30f + lw * 0.5f + i * (lw + 12f), 175f, new Vector2(lw, 46f), names[i], 20);
            p.layerLamps = lamps;
            p.overrideBasisText = LeftLabel("Basis", cv, 30f, 236f, "PILOT PRIORITY", 22, DimC, w - 60f);

            HDivider(cv, 278f);
            LeftLabel("FbwTitle", cv, 30f, 316f, "FLY-BY-WIRE", 28, White, 300f);
            p.fbwModeText = RightLabel("FbwMode", cv, r, 316f, "MANUAL", 30, White, 360f);
            string[] layerNames = { "L1 NONE", "L2 LLM", "L3 LLM+NIL" };
            var fl = new Image[3];
            float fw = (w - 60f - 2f * 20f) / 3f;
            for (int i = 0; i < 3; i++) fl[i] = Lamp($"FbwLayer{i + 1}", cv, 30f + fw * 0.5f + i * (fw + 20f), 386f, new Vector2(fw, 54f), layerNames[i], 22);
            p.fbwLayerLamps = fl;
            p.fbwDetailText = BodyAt(cv, 30f, 432f, w - 60f, 300f, 22);
            return cv;
        }

        // ── 3. Center: main console (THRUST · STATUS · interactive pages) ──
        /// <summary>Main console page names (placeholders only — content via ILapConsolePage implementations).</summary>
        public static readonly string[] ConsolePages = { "SYS", "NAV", "COMM", "CFG" };

        static RectTransform BuildMainConsole(Transform parent, CockpitPanels p)
        {
            var cv = LapCanvas(parent, "Center MainConsole", MainSize, false, interactive: true);
            float w = MainSize.x, r = w - 30f;
            PanelTitle(cv, "MAIN CONSOLE");

            // top: thrust · speed · boost
            LeftLabel("ThrLabel", cv, 30f, 112f, "THR", 24, White, 90f);
            p.thrustFill = GaugeH("ThrBar", cv, In(cv, 130f + 235f, 112f), new Vector2(470f, 16f), White);
            p.thrustValue = RightLabel("ThrValue", cv, r, 112f, "0%", 24, White, 130f);
            LeftLabel("SpdLabel", cv, 30f, 165f, "SPD", 24, White, 90f);
            p.speedFill = GaugeH("SpdBar", cv, In(cv, 130f + 235f, 165f), new Vector2(470f, 16f), Focus);
            p.speedValue = RightLabel("SpdValue", cv, r, 165f, "0/0", 24, White, 130f);
            p.boostText = LeftLabel("Boost", cv, 30f, 215f, "BOOST 2.0s", 24, White, w - 60f);
            HDivider(cv, 255f);

            // ship status
            LeftLabel("StatusTitle", cv, 30f, 290f, "STATUS", 26, White, 300f);
            p.consoleStatusText = BodyAt(cv, 30f, 318f, w - 60f, 175f, 23);
            HDivider(cv, 505f);

            // bottom: interactive display (tabs + pages) — room for touch · ray input extensions
            var screen = cv.gameObject.AddComponent<LapConsoleScreen>();
            float tabsW = w - 60f;
            screen.tabBar = Node("TabBar", cv, In(cv, w * 0.5f, 545f), new Vector2(tabsW, 56f));
            var area = Rounded(Box("PageArea", cv, In(cv, w * 0.5f, 590f + 260f), new Vector2(tabsW, 520f), Inset), RoundedPanel.Shape.RoundedRect, false, 24f);
            Rounded(Box("PageAreaBorder", area.transform, Vector2.zero, new Vector2(tabsW, 520f), Divider), RoundedPanel.Shape.RoundedRect, true, 24f);
            screen.pageArea = area.rectTransform;
            int n = ConsolePages.Length;
            float tw = (tabsW - (n - 1) * 16f) / n;
            for (int i = 0; i < n; i++)
            {
                var tab = Rounded(Box($"Tab{ConsolePages[i]}", screen.tabBar, new Vector2(-tabsW * 0.5f + tw * 0.5f + i * (tw + 16f), 0f), new Vector2(tw, 56f),
                    i == 0 ? LapConsoleScreen.TabOn : LapConsoleScreen.TabOff), RoundedPanel.Shape.RoundedRect, false, 14f);
                tab.raycastTarget = true;
                var btn = tab.gameObject.AddComponent<Button>();
                btn.targetGraphic = tab;
                btn.navigation = new Navigation { mode = Navigation.Mode.None };
                Label("Name", tab.transform, Vector2.zero, ConsolePages[i], 24, White);

                var page = Node($"Page{ConsolePages[i]}", screen.pageArea, Vector2.zero, new Vector2(tabsW, 520f));
                Label("PageTitle", page, new Vector2(0f, 200f), ConsolePages[i], 30, White, TextAnchor.MiddleCenter, tabsW - 40f);
                Label("Placeholder", page, new Vector2(0f, 0f), "INTERACTIVE PAGE — RESERVED\n<size=20>touch / ray input pending</size>", 24, DimC,
                    TextAnchor.MiddleCenter, tabsW - 40f);
                page.gameObject.SetActive(i == 0);
                screen.pages.Add(page);
                screen.tabs.Add(btn);
            }
            return cv;
        }

        // ── 4. BottomCenter: 4 km 3D spherical hologram map + RWR ──
        /// <summary>
        /// A 3D hologram slot instead of a canvas (RectTransform size = sphere diameter → LapConsole layout). Geometry is built by HoloTacticalMap when enabled.
        /// The old flat RWR (rwrArea) is unused — RWR is shown as markers on the sphere surface.
        /// </summary>
        static RectTransform BuildHoloMap(Transform parent, CockpitPanels p, Material holoMaterial)
        {
            var go = new GameObject("BottomCenter HoloMap", typeof(RectTransform));
            go.layer = parent.gameObject.layer;
            go.SetActive(false);   // enable after assigning the material so it builds only once
            var rt = (RectTransform)go.transform;
            rt.SetParent(parent, false);
            var holo = go.AddComponent<HoloTacticalMap>();
            holo.material = holoMaterial;
            go.SetActive(true);
            p.holoMap = holo;
            p.rwrArea = null;
            p.rwrSymbolTemplate = null;
            p.rwrLabel = null;
            return rt;
        }

        // ── 5. InnerRight: map + ship radar (top-down plan) ──
        static RectTransform BuildRadar(Transform parent, CockpitPanels p)
        {
            var cv = LapCanvas(parent, "InnerRight Radar", InnerSize, false);
            float w = InnerSize.x;
            p.radarLabel = PanelTitle(cv, "MAP");

            // map area: at runtime CockpitPanels bakes the whole scene Terrain into MapTexture and hides the scope below (no terrain → scope = radar)
            float ms = 660f;
            var map = Rounded(Box("MapUnderlay", cv, In(cv, w * 0.5f, 410f), new Vector2(ms, ms), new Color(0.03f, 0.06f, 0.08f, 0.45f)),
                RoundedPanel.Shape.RoundedRect, false, 24f);
            var tex = Node("MapTexture", map.transform, Vector2.zero, new Vector2(ms, ms)).gameObject.AddComponent<RawImage>();
            tex.raycastTarget = false;
            tex.enabled = false;
            for (int i = 1; i < 6; i++)
            {
                float o = -ms * 0.5f + i * ms / 6f;
                Box($"GridV{i}", map.transform, new Vector2(o, 0f), new Vector2(1.5f, ms - 24f), new Color(1f, 1f, 1f, 0.05f));
                Box($"GridH{i}", map.transform, new Vector2(0f, o), new Vector2(ms - 24f, 1.5f), new Color(1f, 1f, 1f, 0.05f));
            }

            // radar scope (up = nose)
            float d = 620f;
            var outer = Rounded(Box("RadarScope", map.transform, Vector2.zero, new Vector2(d, d), new Color(0f, 0f, 0f, 0.15f)), RoundedPanel.Shape.Circle, false);
            Rounded(Box("Rim", outer.transform, Vector2.zero, new Vector2(d, d), new Color(1f, 1f, 1f, 0.5f)), RoundedPanel.Shape.Circle, true);
            Rounded(Box("HalfRange", outer.transform, Vector2.zero, new Vector2(d * 0.5f, d * 0.5f), new Color(1f, 1f, 1f, 0.2f)), RoundedPanel.Shape.Circle, true);
            Box("AxisH", outer.transform, Vector2.zero, new Vector2(d, 2f), new Color(1f, 1f, 1f, 0.2f));
            Box("AxisV", outer.transform, Vector2.zero, new Vector2(2f, d), new Color(1f, 1f, 1f, 0.2f));
            var own = Box("OwnShip", outer.transform, Vector2.zero, new Vector2(14f, 14f), new Color(0.45f, 1f, 0.6f, 1f));
            own.rectTransform.localRotation = Quaternion.Euler(0f, 0f, 45f);
            p.radarArea = outer.rectTransform;
            var blip = Box("BlipTemplate", outer.transform, Vector2.zero, new Vector2(20f, 20f), new Color(1f, 0.35f, 0.25f, 1f)).rectTransform;
            blip.gameObject.SetActive(false);
            p.radarBlipTemplate = blip;
            return cv;
        }

        // ── 6. OuterRight: weapon systems ──
        static RectTransform BuildWeapons(Transform parent, CockpitPanels p)
        {
            var cv = LapCanvas(parent, "OuterRight Weapons", OuterSize, false);
            PanelTitle(cv, "WEAPON SYSTEM");
            p.weaponSystemText = BodyAt(cv, 30f, 95f, OuterSize.x - 60f, OuterSize.y - 120f, 26);
            return cv;
        }
    }
}
