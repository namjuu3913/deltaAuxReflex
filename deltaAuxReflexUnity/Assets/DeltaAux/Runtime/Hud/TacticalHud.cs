using System.Collections.Generic;
using System.Text;
using DeltaAux.AI;
using DeltaAux.Combat;
using DeltaAux.Flight;
using UnityEngine;

namespace DeltaAux.Hud
{
    /// <summary>
    /// Tactical HUD — a port of Godot hud/ (hud.gd · hud_center.gd · target_markers.gd · aim_hex.gd · hud_map.gd · hud_wave.gd)
    /// with the same dimensions · colors · shapes. Drawn on a ship-fixed, 50 m collimated world space canvas (shared by VR · desktop).
    ///
    ///   Center: curved pitch tapes left/right + hex pointer, double heading rail, roll ring (green level ticks), top pentagon · honeycomb hexagons,
    ///         integrated instrument crosshair (altitude · speed · MAX · 6 missile slots · Vulcan heat · rifle ammo · AI status line · SYS),
    ///         4 warning arrows (big red arrow on threat)
    ///   Markers: enemy ▽ (rounded out of range / angular in range + red border / engagement bar / filled when locked + distance), missile lock brackets + M number,
    ///         enemy missile △ + inscribed ▽, AI priority P1 P2, aiming X (search · lead · missile lock)
    ///   Surroundings: top-right circular 3D map, bottom BRAINWAVE · MAIN CONSOLE · WEAPON SYSTEM panels, missile warning, hit flash
    ///
    /// Units: Godot drew in screen pixels · "fraction of screen height". Here the reference FOV (80°) screen height is h units and
    /// the same fractions are used → same proportions as the Godot screen at desktop FOV 80. Internal math uses Godot coordinates (y down is +).
    ///
    /// layout = Cockpit (all-around monitor cockpit, requires CockpitDisplay) — all UI appears only on the 360° monitor.
    /// The same drawing code is reused with different targets:
    ///   center       pitch tape · heading rail · roll ring · instrument crosshair (weapons · ammo · overheat) · SYS · missile warning · tunnel vision/G gauge
    ///            → at true 1:1 angles straight ahead on the monitor (same size as the Godot screen, together on the AR front face)
    ///   left window  BRAINWAVE · EEG 4CH (PANIC/RELAX/LOAD/READY) · AI intervention authority (L1~L4) · thrust/speed · MAIN CONSOLE
    ///   right window 3D map · RWR · WEAPON SYSTEM
    ///   AR layer     enemy markers · missile locks · priority · aiming X · lead · gaze Y · threat bearing arrows
    ///            → true direction on the monitor (enemies behind are shown in that direction too)
    ///   Tactical layers (LLM set_tactical_map_layer — TacticalHudLayers.cs): Threat warnings · Radar threat zone 3D shells · Terrain Godot-style terrain
    /// </summary>
    [DefaultExecutionOrder(100)]
    public sealed partial class TacticalHud : MonoBehaviour
    {
        public enum HudLayout { Collimated, Cockpit }

        [Tooltip("Collimated = single collimated HUD like Godot, Cockpit = 3-part curved panels + 360° AR")]
        public HudLayout layout = HudLayout.Collimated;
        [Tooltip("Display used in the Cockpit layout (empty = found on the same object)")]
        public CockpitDisplay cockpit;
        [Tooltip("Virtual height of the cockpit panels (Godot px) — smaller makes text · lines bigger")]
        public float centerVirtualHeight = 420f, sideVirtualHeight = 520f;
        [Tooltip("AR: bearing arrows only for threats beyond this angle (°) from the nose")]
        public float arBearingMinDeg = 30f;
        [Tooltip("Cockpit: target markers (enemies · missiles · lock brackets · lead) directly on the spherical monitor surface (off = AR cube faces)")]
        public bool sphereMarkers = true;
        [Tooltip("Depth: markers at the target's real distance (VR stereo depth = target), up to this distance (m). 0 = all on the monitor surface")]
        public float markerMaxDepth = 200f;
        [Tooltip("Cockpit: width/height ratio of the central HUD on the monitor (heading rail length) — same as the Godot 16:9 screen")]
        public float centerHudAspect = 16f / 9f;

        /// <summary>Whether the central HUD was drawn on the monitor (AR front face) last frame (tests).</summary>
        public bool CenterDrawnOnMonitor { get; private set; }

        [Tooltip("Cockpit rig to attach the HUD to (forward = reticle)")]
        public Transform rig;
        public Camera viewCamera;
        [Tooltip("HUD plane distance (m) — farther keeps focus with targets in VR")]
        public float distance = 50f;
        public bool visible = true;
        [Tooltip("HUD size multiplier (excluding bottom panels) — Godot ui_scale")]
        [Range(0.3f, 1.2f)] public float uiScale = 1f;
        [Tooltip("Screen height at this FOV (°) = Godot screen height")]
        public float referenceFovDeg = 80f;
        [Tooltip("Reference screen height of Godot pixel dimensions (px)")]
        public float referenceScreenPx = 1080f;

        [Header("Pitch Tape")]
        public float tapeMidX = 0.33f, tapeCurve = 0.31f, tapeTop = 0.48f, tapeBottom = 0.28f, tapePxPerDeg = 0.0085f;
        [Header("Heading Rail")]
        public float railHalfGap = 0.0115f, railPxPerDeg = 0.0115f;
        [Header("Center")]
        public float ringRadius = 0.215f, warningArrowDistV = 0.24f, warningArrowDistH = 0.283f, topClusterY = 0.274f;
        [Range(0.2f, 1.5f)] public float crosshairScale = 0.4f;
        [Range(0.2f, 1.5f)] public float ringScale = 0.6f;
        [Range(0.1f, 1f)] public float tickAlpha = 0.5f;
        public float baseLineWidth = 2f;
        [Header("Panels")]
        public int maxLogLines = 4;
        [Range(0.3f, 1f)] public float bottomWidthRatio = 0.675f;
        [Tooltip("Off-screen enemies within this distance → threat arrows (m)")]
        public float threatRange = 150f;

        // ── Godot colors ──
        static readonly Color Primary = new Color(0.92f, 0.95f, 1f, 0.62f), DimC = new Color(0.92f, 0.95f, 1f, 0.4f),
            White = new Color(1f, 1f, 1f, 0.85f), FillC = new Color(0.02f, 0.03f, 0.05f, 0.35f),
            Horizon = new Color(0.7f, 1f, 0.82f, 0.8f), Warning = new Color(1f, 0.82f, 0.25f, 0.85f),
            Threat = new Color(1f, 0.2f, 0.2f, 0.95f);
        static readonly Color HudPrimary = new Color(0.94f, 0.97f, 1f, 0.85f), HudGreen = new Color(0.6f, 1f, 0.72f, 0.9f),
            HudFocus = new Color(0.65f, 0.85f, 1f, 0.9f), HudRed = new Color(1f, 0.2f, 0.2f, 0.95f),
            PanelBg = new Color(0.02f, 0.03f, 0.05f, 0.4f), MapBg = new Color(0.02f, 0.03f, 0.05f, 0.3f);
        static readonly Color EnemyIn = new Color(0.45f, 0.6f, 1f, 0.95f), EnemyOut = new Color(0.6f, 0.6f, 0.95f, 0.85f),
            EnemyRing = new Color(1f, 0.55f, 0.55f, 0.95f), EnemyDetect = new Color(0.72f, 0.42f, 0.42f, 0.95f),
            Locked = new Color(1f, 0.1f, 0.15f, 1f), MissileC = new Color(1f, 0.82f, 0f, 1f),
            Incoming = new Color(0.92f, 0.25f, 0.27f, 1f), IncomingFill = new Color(1f, 0.6f, 0.62f, 0.55f),
            Spotted = new Color(0.92f, 0.95f, 1f, 0.9f),
            PriorityC = new Color(1f, 0.75f, 0.2f, 1f);
        // aiming X (Godot GazeReticle.draw_x)
        const float XRadius = 46f, XBarThick = 0.095f;
        GazeReticleView gazeView;
        // spherical marker faces (borrowed every frame)
        readonly List<HudSphereSlot> slots = new List<HudSphereSlot>();
        int slotsUsed;
        bool arSlotMode;
        float arOutline = 1.5f;

        /// <summary>Number of marker faces drawn on the sphere last frame (tests).</summary>
        public int SphereMarkerCount { get; private set; }
        /// <summary>Spherical marker face i (tests).</summary>
        public HudSphereSlot SphereSlot(int i) => i >= 0 && i < slots.Count ? slots[i] : null;

        HudSphereSlot NextSlot()
        {
            if (slotsUsed >= slots.Count)
            {
                var f = faces[0];
                slots.Add(new HudSphereSlot(arRef, CockpitPanelsFactory.UiRadius - 0.03f, f.metersPerUnit / f.distance, slots.Count));
            }
            var sl = slots[slotsUsed++];
            sl.SetVisible(true);
            sl.Begin();
            sl.pen.OutlineExtra = arOutline;
            return sl;
        }
        static readonly Color XBar = new Color(0.94f, 0.97f, 1f, 0.7f), XTick = new Color(0.94f, 0.97f, 1f, 0.55f),
            XBarLocked = new Color(1f, 0.18f, 0.18f, 0.55f), XTickLocked = new Color(0.3f, 0.6f, 1f, 0.6f),
            XBarInner = new Color(0.03f, 0.04f, 0.07f, 0.45f), LeadDash = new Color(1f, 0.18f, 0.18f, 0.55f);

        HudSurface hud;     // surface currently being drawn
        HudPen pen;
        HudSpace space;     // surface used for projection now (collimated plane or AR cube face)
        HudSpace main;      // Collimated
        HudSpace[] faces;   // Cockpit AR: 0 front · 1 right · 2 back · 3 left · 4 up · 5 down (owned by CockpitDisplay)
        Transform arRef;    // AR projection origin = monitor center
        BCIStateReceiver bci;
        OverrideLayers layers;
        FbwModeController modes;
        ShipFlight ship;
        ShipWeapons weapons;
        ShipTargeting targeting;
        PlayerHull hull;
        TacticalAssistBridge bridge;
        NilLink nil;
        TargetPriority priority;
        FlyByWire fbw;

        float h;        // reference screen height × uiScale (units)
        float hs;       // reference screen height (units, unscaled — bottom panels)
        float halfW;    // half screen width (units)
        float px;       // 1 Godot px → units
        float time;
        float damageFlash;
        readonly List<string> logLines = new List<string>();
        string lastLog = "";
        float startTime;
        float prioritySysUntil;
        string aiOverrideShown = "";
        float aiOverrideUntil;

        // brainwave synthetic waveform (hud_wave.gd)
        const int WaveSamples = 96;
        readonly float[] wave = new float[WaveSamples];
        float waveFreq = 1.2f, waveAmp = 0.45f, waveNoise = 0.05f, wavePhase;
        Color waveColor = new Color(0.6f, 1f, 0.72f, 0.85f);

        float LW => baseLineWidth * uiScale * px;

        void Awake()
        {
            ship = GetComponent<ShipFlight>();
            weapons = GetComponent<ShipWeapons>();
            targeting = GetComponent<ShipTargeting>();
            hull = GetComponent<PlayerHull>();
            bridge = GetComponent<TacticalAssistBridge>();
            nil = GetComponent<NilLink>();
            priority = GetComponent<TargetPriority>();
            fbw = GetComponent<FlyByWire>();
            bci = GetComponent<BCIStateReceiver>();
            layers = GetComponent<OverrideLayers>();
            modes = GetComponent<FbwModeController>();
            CombatLog.Message += OnLog;
            if (hull != null) hull.Damaged += (amount, _) => damageFlash = Mathf.Clamp(Mathf.Max(damageFlash, Mathf.Clamp(amount / 25f, 0.3f, 1f) * 0.45f), 0f, 0.6f);
            if (priority != null) priority.PriorityReady += (r, s, src) => { if (r.Count > 0) prioritySysUntil = Time.time + 3f; };
            startTime = Time.time;
        }

        void Start()
        {
            if (viewCamera == null) viewCamera = GetComponentInChildren<Camera>();
            if (rig == null) rig = viewCamera != null ? viewCamera.transform.parent : transform;
            if (cockpit == null) cockpit = GetComponent<CockpitDisplay>();
            if (layout == HudLayout.Cockpit && cockpit != null)
            {
                cockpit.EnsureBuilt();
                faces = cockpit.ArFaces;
                arRef = cockpit.Pivot;
                Use(faces[0]);
            }
            else
            {
                if (layout == HudLayout.Cockpit) Debug.LogWarning("[TacticalHud] Cockpit layout but no CockpitDisplay → Collimated");
                layout = HudLayout.Collimated;
                main = new HudSpace(rig, viewCamera, distance);
                Use(main);
            }
            OnLog("SYS: TACTICAL HUD ONLINE");
        }

        void OnDestroy()
        {
            CombatLog.Message -= OnLog;
            foreach (var sl in slots) sl.Destroy();
        }

        bool IsCockpit => faces != null;

        /// <summary>Altitude above terrain (m). none if there is no terrain.</summary>
        string AltText(string none)
        {
            float? agl = GroundProbe.AltitudeAgl(transform.position);
            return agl.HasValue ? $"{agl.Value:0}" : none;
        }

        /// <summary>Switch the drawing target.</summary>
        void Use(HudSurface s)
        {
            hud = s;
            pen = s.pen;
            if (s is HudSpace sp) space = sp;
        }

        /// <summary>The cube face that the monitor-relative direction points at the most (CockpitDisplay.FaceRotations order).</summary>
        static int FaceOf(Vector3 l)
        {
            float ax = Mathf.Abs(l.x), ay = Mathf.Abs(l.y), az = Mathf.Abs(l.z);
            if (az >= ax && az >= ay) return l.z >= 0f ? 0 : 2;
            if (ax >= ay) return l.x >= 0f ? 1 : 3;
            return l.y >= 0f ? 4 : 5;
        }

        /// <summary>AR: picks the face where that world point is (tests · debugging).</summary>
        public int ArFaceOf(Vector3 world) => FaceOf((arRef != null ? arRef : rig).InverseTransformPoint(world));

        /// <summary>Canvas of AR face i (tests).</summary>
        public HudSurface ArFace(int i) => faces != null && i >= 0 && i < faces.Length ? faces[i] : null;

        /// <summary>Collimated HUD canvas (Collimated, tests).</summary>
        public HudSurface Main => main;

        /// <summary>Target markers drawn per AR face last frame (tests).</summary>
        public int[] ArMarkerCounts { get; } = new int[6];
        /// <summary>Number of AR threat bearing arrows last frame (tests).</summary>
        public int ArBearingArrows { get; private set; }

        void OnLog(string text)
        {
            if (text == lastLog) return;   // ignore the same text as last time
            lastLog = text;
            logLines.Add($"<color=#8a929c>{Time.time - startTime:000.0}</color>  {text}");
            while (logLines.Count > maxLogLines) logLines.RemoveAt(0);
        }

        // ── Godot coordinates (y down +) → canvas ──
        static Vector2 F(Vector2 g) => new Vector2(g.x, -g.y);
        void L(Vector2 a, Vector2 b, Color c, float w) => pen.Line(F(a), F(b), c, w);
        void Cap(Vector2 a, Vector2 b, Color c, float w, bool outlined = true) => pen.Capsule(F(a), F(b), c, w, outlined);
        void Poly(IList<Vector2> pts, Color c, float w, bool closed = false)
        {
            var f = new Vector2[pts.Count];
            for (int i = 0; i < f.Length; i++) f[i] = F(pts[i]);
            pen.Polyline(f, c, w, closed);
        }
        void FillG(IList<Vector2> pts, Color c)
        {
            var f = new Vector2[pts.Count];
            for (int i = 0; i < f.Length; i++) f[i] = F(pts[i]);
            pen.FillPoly(f, c);
        }
        void Dash(Vector2 a, Vector2 b, Color c, float w, float dash) => pen.Dashed(F(a), F(b), c, w, dash);
        void ArcG(Vector2 c, float r, Color col, float w) => pen.Arc(F(c), r, col, w);
        int Fs(float basePx, int min = 6) => Mathf.Max(Mathf.RoundToInt(Mathf.Max(basePx * uiScale, min) * px), 4);

        /// <summary>Godot text(pos) — pos = left baseline.</summary>
        void Txt(Vector2 g, string s, int size, Color c, TextAnchor a = TextAnchor.LowerLeft, float width = 600f, FontStyle st = FontStyle.Normal)
            => hud.Text(F(g) + new Vector2(0f, -size * 0.28f), s, size, c, a, width, st);
        /// <summary>Godot text_centered(center) — centered on center.x, y is the baseline.</summary>
        void TxtC(Vector2 g, string s, int size, Color c) => Txt(g, s, size, c, TextAnchor.LowerCenter);

        static Color A(Color c, float a) => new Color(c.r, c.g, c.b, a);
        static Color Mul(Color c, float k) => new Color(c.r, c.g, c.b, c.a * k);

        // ─────────────────────────────────────────────
        void LateUpdate()
        {
            if (hud == null) return;
            SyncLayers();   // tactical layers (3D threat shells · tactical terrain) — applied even with the HUD hidden
            if (IsCockpit) cockpit.SetUiVisible(visible);
            else main.SetVisible(visible);
            if (!visible) return;
            float dt = Time.deltaTime;
            time += dt;
            damageFlash = Mathf.Max(damageFlash - dt * 1.2f, 0f);
            UpdateWave(dt);

            if (IsCockpit)
            {
                DrawCockpit();
                return;
            }
            SetArMetrics();
            main.Begin();
            DrawDamageFlash();
            pen.OutlineExtra = 3f * uiScale * px;
            DrawCenter();
            pen.OutlineExtra = 1.5f * uiScale * px;
            DrawMarkers();
            DrawLayerMarkers();
            DrawAim();
            DrawLookMarker();
            pen.OutlineExtra = 1f * uiScale * px;
            DrawGaze();
            pen.OutlineExtra = 3f * px;
            DrawMap();
            DrawBottomPanels();
            DrawMissileWarning();
            main.End();
        }

        /// <summary>Collimated plane · AR face dimensions (reference FOV screen = Godot screen).</summary>
        void SetArMetrics()
        {
            float k = space.metersPerUnit;
            hs = 2f * Mathf.Tan(referenceFovDeg * 0.5f * Mathf.Deg2Rad) * space.distance / k;
            h = hs * uiScale;
            px = hs / referenceScreenPx;
            float aspect = viewCamera != null ? viewCamera.aspect : 16f / 9f;
            halfW = hs * aspect * 0.5f;
        }

        /// <summary>Cockpit panel dimensions: canvas = RT pixels, origin at center. 1 Godot px = panel height / virtual height.</summary>
        void SetPanelMetrics(HudPanelSurface s, float virtualHeight, float contentFill)
        {
            hs = s.height * contentFill;
            h = hs * uiScale;
            px = s.height / Mathf.Max(virtualHeight, 50f);
            halfW = s.width * 0.5f;
        }

        // ═════════════════════════════════════════════
        //  Cockpit layout (CockpitDisplay: central HUD on the 360° monitor + AR layer + left · right instrument windows)
        // ═════════════════════════════════════════════
        void DrawCockpit()
        {
            bool windows = cockpit.HasWindows;   // if the scene has editable panels (CockpitPanels), the left · right windows aren't drawn
            foreach (var f in faces) f.Begin();
            if (windows)
            {
                cockpit.Left.Begin();
                cockpit.Right.Begin();
            }

            // ── Central HUD: the scene's editable central HUD (CockpitPanels) if present, otherwise straight ahead on the monitor (AR front face) at true 1:1 angles ──
            bool sceneCenter = cockpit.ScenePanels != null && cockpit.ScenePanels.HasCenter;
            if (!sceneCenter)
            {
                Use(faces[0]);
                SetArMetrics();
                halfW = hs * centerHudAspect * 0.5f;   // heading rail width (the monitor has no screen edges)
                faces[0].pen.OutlineExtra = 3f * uiScale * px;
                DrawCenter();
                DrawGLoad();
                DrawMissileWarning();
            }
            CenterDrawnOnMonitor = !sceneCenter;

            // ── AR: true direction (OnScreen picks the cube face on each draw) ──
            for (int i = 0; i < ArMarkerCounts.Length; i++) ArMarkerCounts[i] = 0;
            Use(faces[0]);
            SetArMetrics();
            // markers · aiming go on small faces on the spherical monitor surface (sphereMarkers) — so they don't look angular at cube face borders
            slotsUsed = 0;
            arSlotMode = sphereMarkers && arRef != null;
            arOutline = 1.5f * uiScale * px;
            foreach (var f in faces) f.pen.OutlineExtra = arOutline;
            DrawMarkers();
            DrawLayerMarkers();   // tactical layer markers (Threat warnings · Radar positions)
            DrawAim();
            DrawLookMarker();
            arOutline = 1f * uiScale * px;
            foreach (var f in faces) f.pen.OutlineExtra = arOutline;
            DrawGaze();
            arSlotMode = false;
            for (int i = 0; i < slots.Count; i++)
            {
                if (i < slotsUsed) slots[i].End();
                else slots[i].SetVisible(false);
            }
            SphereMarkerCount = slotsUsed;
            Use(faces[0]);
            foreach (var f in faces) f.pen.OutlineExtra = 3f * uiScale * px;
            DrawThreatBearingsAr();

            if (windows)
            {
                // ── Left window ──
                Use(cockpit.Left);
                SetPanelMetrics(cockpit.Left, sideVirtualHeight, 1f);
                pen.OutlineExtra = 3f * px;
                DrawLeftPanel();

                // ── Right window ──
                Use(cockpit.Right);
                SetPanelMetrics(cockpit.Right, sideVirtualHeight, 1f);
                pen.OutlineExtra = 3f * px;
                DrawRightPanel();
                cockpit.Left.End();
                cockpit.Right.End();
            }
            foreach (var f in faces) f.End();
            Use(faces[0]);
        }

        // ═════════════════════════════════════════════
        //  Central instruments (hud_center.gd)
        // ═════════════════════════════════════════════
        float pitchRad, rollRad, headingDeg;

        void DrawCenter()
        {
            Vector3 f = transform.forward;
            pitchRad = Mathf.Asin(Mathf.Clamp(f.y, -1f, 1f));
            rollRad = Mathf.Atan2(transform.right.y, transform.up.y);   // + = left roll (right wing up)
            headingDeg = Mathf.Repeat(Mathf.Atan2(f.x, f.z) * Mathf.Rad2Deg, 360f);

            foreach (float side in new[] { -1f, 1f })
            {
                DrawHeadingRail(side);
                DrawPitchTape(side);
                DrawTopSide(side);
            }
            DrawRing();
            DrawCrosshair();
            DrawTopCenter();
            if (!IsCockpit) DrawWarningArrows();   // cockpit: threat bearings via AR (DrawThreatBearingsAr)
        }

        float TapeX(float y) => tapeMidX * h + tapeCurve * y * y / h;

        void DrawPitchTape(float side)
        {
            float ppd = tapePxPerDeg * h, pitchDeg = pitchRad * Mathf.Rad2Deg;
            float top = -tapeTop * h, bottom = tapeBottom * h;
            float hexHw = 0.031f * h, hexHh = 0.023f * h;
            var curve = new Vector2[41];
            for (int i = 0; i < 41; i++)
            {
                float y = Mathf.Lerp(top, bottom, i / 40f);
                curve[i] = new Vector2(TapeX(y) * side, y);
            }
            Poly(curve, Mul(DimC, 0.5f), 1f * px);

            int d0 = Mathf.CeilToInt((pitchDeg - bottom / ppd) / 2f) * 2;
            int d1 = Mathf.FloorToInt((pitchDeg - top / ppd) / 2f) * 2;
            for (int d = Mathf.Max(d0, -90); d <= Mathf.Min(d1, 90); d += 2)
            {
                float y = -(d - pitchDeg) * ppd;
                if (Mathf.Abs(y) < hexHh * 1.4f) continue;
                float span = y < 0f ? top : bottom;
                float fade = Mathf.Clamp01((1f - Mathf.Abs(y / span)) * 4f);
                bool major = d % 10 == 0;
                float x = TapeX(y);
                float len = (major ? 0.026f : 0.012f) * h;
                Color col = Mul(major ? Primary : DimC, fade);
                L(new Vector2(x * side, y), new Vector2((x - len) * side, y), Mul(col, tickAlpha), major ? LW : LW * 0.6f);
                if (major)
                {
                    int fs = Fs(9f);
                    float tx = (x + 0.008f * h) * side;
                    Txt(new Vector2(tx, y + fs * 0.35f), d.ToString(), fs, A(White, fade), side < 0f ? TextAnchor.LowerRight : TextAnchor.LowerLeft, 120f);
                }
            }
            var c = new Vector2(TapeX(0f) * side, 0f);
            var hex = new[]
            {
                c + new Vector2(-hexHw, 0), c + new Vector2(-hexHw * 0.5f, -hexHh), c + new Vector2(hexHw * 0.5f, -hexHh),
                c + new Vector2(hexHw, 0), c + new Vector2(hexHw * 0.5f, hexHh), c + new Vector2(-hexHw * 0.5f, hexHh),
            };
            FillG(hex, FillC);
            Poly(hex, Primary, LW, true);
            Chevron(c, new Vector2(side, 0), 0.008f * h, 0.006f * h, White, LW);

            // velocity vector caret: inward-pointing triangle on the tape at the flight path angle (vertical angle of the velocity)
            if (VelocityShown(out Vector3 vel))
            {
                float gamma = Mathf.Asin(Mathf.Clamp(vel.normalized.y, -1f, 1f)) * Mathf.Rad2Deg;
                float ly = Mathf.Clamp(-(gamma - pitchDeg) * ppd, top, bottom);
                float lx = TapeX(ly) * side, cs = 0.012f * h;
                var tri = new[] { new Vector2(lx, ly), new Vector2(lx + cs * 1.4f * side, ly - cs), new Vector2(lx + cs * 1.4f * side, ly + cs) };
                Color lc = VecColor();
                FillG(tri, Mul(lc, 0.6f));
                Poly(tri, lc, LW, true);
            }
        }

        const float VecMinSpeed = 3f;

        /// <summary>Whether it's moving enough to draw the velocity vector (vel = world velocity).</summary>
        bool VelocityShown(out Vector3 vel)
        {
            vel = ship != null && ship.Body != null ? ship.Body.linearVelocity : Vector3.zero;
            return vel.sqrMagnitude > VecMinSpeed * VecMinSpeed;
        }

        bool PitchLockedNow => modes != null && modes.isActiveAndEnabled && modes.PitchLocked;

        Color VecColor() => PitchLockedNow ? Warning : HudGreen;

        /// <summary>
        /// Velocity vector marker (flight path marker): circle + wing symbol in the direction the ship is actually moving, "VEC +xx°" beside it (flight path angle).
        /// Pinned to the edge + arrow if off-screen. In Ground Skim, "PITCH LOCK · ASC/DESC" (pitch input ignored, altitude only via up · down).
        /// </summary>
        void DrawLookMarker()
        {
            if (!VelocityShown(out Vector3 vel)) return;
            Vector3 world = rig.position + vel.normalized * 10000f;
            Vector2 g;
            bool clamped = false;
            if (IsCockpit)
            {
                if (!OnScreen(world, out g)) return;   // 360° monitor: on the face in that direction
            }
            else
            {
                Vector3 l = rig.InverseTransformDirection(vel);
                if (l.z < 0.05f * vel.magnitude)
                {
                    // moving backwards: an arrow in that direction at the screen edge
                    var d2 = new Vector2(l.x, -l.y);
                    if (d2.sqrMagnitude < 1e-6f) d2 = Vector2.up;
                    g = d2.normalized * 1e4f;
                }
                else
                {
                    if (!space.Project(world, out var p)) return;
                    g = new Vector2(p.x, -p.y);
                }
                float mx = halfW * 0.92f, my = hs * 0.5f * 0.88f;
                if (Mathf.Abs(g.x) > mx || Mathf.Abs(g.y) > my)
                {
                    float k = Mathf.Min(mx / Mathf.Max(Mathf.Abs(g.x), 1e-3f), my / Mathf.Max(Mathf.Abs(g.y), 1e-3f));
                    g *= k;
                    clamped = true;
                }
            }
            float u = uiScale * px, r = 9f * u;
            Color col = VecColor();
            var circle = new Vector2[20];
            for (int i = 0; i < circle.Length; i++)
            {
                float a = i * Mathf.PI * 2f / circle.Length;
                circle[i] = g + new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * r;
            }
            Poly(circle, col, LW * 1.2f, true);
            L(g + new Vector2(-r, 0f), g + new Vector2(-r * 2.4f, 0f), col, LW * 1.2f);
            L(g + new Vector2(r, 0f), g + new Vector2(r * 2.4f, 0f), col, LW * 1.2f);
            L(g + new Vector2(0f, -r), g + new Vector2(0f, -r * 1.9f), col, LW * 1.2f);
            if (clamped) Chevron(g + g.normalized * r * 3.2f, g.normalized, r * 0.8f, r * 0.7f, col, LW * 1.2f);

            int fs = Fs(10f);
            float gamma = Mathf.Asin(Mathf.Clamp(vel.normalized.y, -1f, 1f)) * Mathf.Rad2Deg;
            string label = $"VEC {(gamma >= 0f ? "+" : "-")}{Mathf.Abs(gamma):0}°" + (PitchLockedNow ? "  PITCH LOCK · ASC/DESC" : "");
            Txt(g + new Vector2(r * 2.8f, fs * 0.4f), label, fs, col, TextAnchor.LowerLeft, 400f);
        }

        void DrawHeadingRail(float side)
        {
            float g = railHalfGap * h, inner = tapeMidX * h + 0.031f * h, outer = halfW;
            L(new Vector2(inner * side, -g), new Vector2(outer * side, -g), Primary, LW);
            L(new Vector2(inner * side, g), new Vector2(outer * side, g), Primary, LW);
            float ppd = railPxPerDeg * h, hatch = 0.011f * h;
            int fs = Fs(9f);
            float lo = headingDeg + (side < 0f ? -outer / ppd : inner / ppd);
            float hi = headingDeg + (side < 0f ? -inner / ppd : outer / ppd);
            for (int kk = Mathf.CeilToInt(lo / 5f); kk <= Mathf.FloorToInt(hi / 5f); kk++)
            {
                int d = kk * 5;
                float x = (d - headingDeg) * ppd;
                if (Mathf.Abs(x) < inner + hatch || Mathf.Abs(x) > outer) continue;
                float lean = -0.6f * hatch * side;
                Color hc = Mul(Primary, tickAlpha);
                L(new Vector2(x, -g), new Vector2(x + lean, -g - hatch), hc, LW);
                L(new Vector2(x, g), new Vector2(x - lean, g + hatch), hc, LW);
                if (d % 10 == 0) TxtC(new Vector2(x, fs * 0.35f), HeadingLabel(((d % 360) + 360) % 360), fs, White);
            }
        }

        static string HeadingLabel(int d) => d switch { 0 => "N", 90 => "E", 180 => "S", 270 => "W", _ => d.ToString("000") };

        void DrawRing()
        {
            float r = ringRadius * h * ringScale;
            float cr = Mathf.Cos(rollRad), sr = Mathf.Sin(rollRad);
            Vector2 Rot(Vector2 v) => new Vector2(v.x * cr - v.y * sr, v.x * sr + v.y * cr);   // Godot draw_set_transform(rotation = roll)
            foreach (float side in new[] { -1f, 1f })
                for (int i = -5; i <= 5; i++)
                {
                    float a = i * 12f * Mathf.Deg2Rad;
                    var dir = new Vector2(Mathf.Cos(a) * side, Mathf.Sin(a));
                    bool longT = i % 2 == 0 && Mathf.Abs(i) < 5;
                    if (i == 0)
                    {
                        L(Rot(dir * r * 0.82f), Rot(dir * r), Horizon, LW + 1f * px);
                        continue;
                    }
                    float r0 = r * (longT ? 0.88f : 0.93f);
                    Color tc = longT ? Primary : DimC;
                    L(Rot(dir * r0), Rot(dir * r), Mul(tc, tickAlpha), longT ? LW : LW * 0.75f);
                }
        }

        /// <summary>Small ground direction arrow left of the altimeter (same dimensions as the scene HUD BuildAltDownArrow): centered on c (Godot coordinates), arrow tip toward real gravity.</summary>
        void DrawAltDownArrow(Vector2 c, float u)
        {
            float ang = HmdGauges.DownAngle(transform, out float k) * Mathf.Deg2Rad;
            if (k <= 0.01f) return;
            Color col = Mul(HmdGauges.Ground, k);
            float ca = Mathf.Cos(ang), sa = Mathf.Sin(ang);
            Vector2 P(Vector2 v) => c + F(new Vector2(v.x * ca - v.y * sa, v.x * sa + v.y * ca));   // rotate relative to up + into Godot (down +)
            float half = CockpitPanelsFactory.AltArrowHalf * u, head = CockpitPanelsFactory.AltArrowHead * u, w = LW * 1.25f;
            L(P(new Vector2(0f, half)), P(new Vector2(0f, -half)), col, w);
            L(P(new Vector2(-head, -half + head)), P(new Vector2(0f, -half)), col, w);
            L(P(new Vector2(head, -half + head)), P(new Vector2(0f, -half)), col, w);
        }

        /// <summary>
        /// HMD ground indicator (HmdGauges shape — same as GazeReticleView): around c (Godot coordinates) at radius ringR, toward real gravity.
        /// Thick orange ground arc + hatching + double chevron. Fades when the direction is ambiguous. widthMul = line width multiplier (slightly thinner on the HMD).
        /// </summary>
        void DrawGround(Vector2 c, float ringR, float widthMul)
        {
            float ang = HmdGauges.DownAngle(transform, out float k) * Mathf.Deg2Rad;
            if (k <= 0.01f) return;
            Color col = Mul(HmdGauges.Ground, k), hatch = Mul(HmdGauges.GroundHatch, k);
            float ca = Mathf.Cos(ang), sa = Mathf.Sin(ang);
            Vector2 P(Vector2 v) => c + F(new Vector2(v.x * ca - v.y * sa, v.x * sa + v.y * ca));   // rotate relative to up + into Godot (down +)
            float r = ringR * 1.04f, span = HmdGauges.GroundSpan, w = LW * 2f * widthMul;
            for (int i = 0; i < 14; i++)
            {
                float a0 = (-90f - span + 2f * span * i / 14f) * Mathf.Deg2Rad, a1 = (-90f - span + 2f * span * (i + 1) / 14f) * Mathf.Deg2Rad;
                L(P(new Vector2(Mathf.Cos(a0), Mathf.Sin(a0)) * r), P(new Vector2(Mathf.Cos(a1), Mathf.Sin(a1)) * r), col, w);
            }
            for (int i = 0; i <= 8; i++)
            {
                float a = (-90f - span + 2f * span * i / 8f) * Mathf.Deg2Rad;
                var d = new Vector2(Mathf.Cos(a), Mathf.Sin(a));
                L(P(d * r), P(d * (r + ringR * HmdGauges.HatchLen) + new Vector2(-d.y, d.x) * ringR * HmdGauges.HatchSlant), hatch, w * 0.5f);
            }
            float cw = ringR * HmdGauges.ChevronHalf;
            for (int q = 0; q < 2; q++)
            {
                float c0 = ringR * (HmdGauges.ChevronInner + 0.02f + q * HmdGauges.ChevronGap), c1 = c0 + ringR * 0.1f;
                L(P(new Vector2(-cw, -c0)), P(new Vector2(0f, -c1)), col, w);
                L(P(new Vector2(cw, -c0)), P(new Vector2(0f, -c1)), col, w);
            }
        }

        void DrawCrosshair()
        {
            float ringR = ringRadius * h * ringScale;
            float u = ringR * crosshairScale / 0.3f;
            float lw = LW, gap = 0.067f * u, arm = 0.56f * u, cap = 0.03f * u;
            int weapon = weapons != null ? (int)weapons.Current : 0;
            foreach (float s in new[] { -1f, 1f })
            {
                L(new Vector2(gap * s, 0), new Vector2(arm * s, 0), White, lw);
                L(new Vector2(arm * s, -cap), new Vector2(arm * s, cap), White, lw);
            }
            int fs = Fs(12f);
            float ty = -0.05f * u;
            TxtC(new Vector2(-0.36f * u, ty), AltText("----"), fs, White);   // altitude: above terrain (---- without terrain)
            DrawAltDownArrow(new Vector2(CockpitPanelsFactory.AltArrowX * u, ty - fs * 0.55f), u);   // ground arrow left of the altimeter
            TxtC(new Vector2(0.45f * u, ty), $"{ship.Speed:0}", fs, White);
            if (weapons != null) DrawMissileSlots(u, weapon == (int)Weapon.Missile);
            int limFs = Fs(10f);
            TxtC(new Vector2(0.45f * u, 0.12f * u + limFs), $"MAX {ship.EffectiveSpeedLimit:0}", limFs, DimC);

            L(new Vector2(0, -gap), new Vector2(0, -0.19f * u), White, lw);
            L(new Vector2(0, gap), new Vector2(0, 0.8f * u), AiColor(), lw);

            if (weapons != null)
            {
                var w = weapons;
                float y0 = 0.16f * u, y1 = 0.5f * u, gw = 0.036f * u;
                Color gunCol = White;
                float gunFill = w.GunOverheatLeft > 0f ? 1f - w.GunOverheatLeft / Mathf.Max(w.gunOverheatCooldown, 0.01f) : 1f - w.GunHeat;
                if (w.GunOverheatLeft > 0f) gunCol = Mul(Threat, 0.45f + 0.55f * Mathf.Abs(Mathf.Sin(time * 6f)));
                else if (w.GunHeat > 0.85f) gunCol = new Color(1f, 0.55f, 0.2f, 0.95f);
                else if (w.GunHeat > 0.6f) gunCol = Warning;
                VGauge(-0.055f * u, y0, y1, gw, gunFill, gunCol, weapon == 0);
                Color rifleCol = White;
                float rifleFill = HmdGauges.RightBar(w, out bool rightLoading);
                if (rightLoading) rifleCol = Warning;
                else if (rifleFill <= 0.25f) rifleCol = new Color(1f, 0.55f, 0.2f, 0.95f);
                VGauge(0.055f * u, y0, y1, gw, rifleFill, rifleCol, weapon == 1 || weapon == (int)Weapon.Cannon);
            }

            SysStatus(out string sys, out Color sysCol);
            int sysFs = Fs(13f);
            float sysY = Mathf.Max(ringR, 0.8f * u) + 0.08f * ringR + sysFs;
            TxtC(new Vector2(0, sysY), sys, sysFs, sysCol);
        }

        static Color DimIf(Color c, bool active) => active ? c : Mul(c, 0.4f);

        void VGauge(float x, float y0, float y1, float w, float fill, Color col, bool active)
        {
            L(new Vector2(x, y1), new Vector2(x, y0), A(White, 0.14f), w);
            fill = Mathf.Clamp01(fill);
            if (fill > 0.005f) L(new Vector2(x, y1), new Vector2(x, Mathf.Lerp(y1, y0, fill)), DimIf(col, active), w);
        }

        /// <summary>HMD mini gauges (HmdGauges rules): left/right remaining bars + ground indicator around reticle c (Godot coordinates) · radius r.</summary>
        void DrawHmdGauges(Vector2 c, float r)
        {
            if (weapons != null)
            {
                int weapon = (int)weapons.Current;
                float gun = HmdGauges.Gun(weapons, time, out Color gc);
                float rifle = HmdGauges.Rifle(weapons, out Color rc);
                float t = Mathf.Max(r * HmdGauges.BarThick, 1.5f * px);
                foreach (float s in new[] { -1f, 1f })
                {
                    var a = c + new Vector2(s * r * HmdGauges.BarInner, 0f);
                    var b = c + new Vector2(s * r * HmdGauges.BarOuter, 0f);
                    float v = Mathf.Clamp01(s < 0f ? gun : rifle);
                    L(a, b, HmdGauges.Track, t);
                    bool on = s < 0f ? weapon == 0 : weapon == 1 || weapon == (int)Weapon.Cannon;
                    if (v > 0.005f) L(a, Vector2.Lerp(a, b, v), DimIf(s < 0f ? gc : rc, on), t);
                }
            }
            DrawGround(c, r * HmdGauges.DownRadius / 1.04f, 0.75f);
        }

        void DrawMissileSlots(float u, bool active)
        {
            var states = weapons.MissileSlotStates();
            float sz = 0.046f * u, gap = 0.03f * u, y = 0.025f * u, outer = 0.54f * u;
            float w = Mathf.Max(LW * 0.6f, 1f * px);
            for (int i = 0; i < states.Length; i++)
            {
                int k = i % 3;
                float x0 = i < 3 ? -outer + k * (sz + gap) : outer - sz - (2 - k) * (sz + gap);
                var rect = new[] { new Vector2(x0, y), new Vector2(x0 + sz, y), new Vector2(x0 + sz, y + sz), new Vector2(x0, y + sz) };
                float v = states[i];
                if (v >= 1f)
                {
                    FillG(rect, DimIf(A(White, 0.85f), active));
                    Poly(rect, DimIf(White, active), w, true);
                }
                else if (v >= 0f)
                {
                    float top = y + sz * (1f - v);
                    FillG(new[] { new Vector2(x0, top), new Vector2(x0 + sz, top), new Vector2(x0 + sz, y + sz), new Vector2(x0, y + sz) }, DimIf(A(Warning, 0.6f), active));
                    Poly(rect, DimIf(A(White, 0.5f), active), w, true);
                }
                else Poly(rect, A(White, 0.14f), w, true);
            }
        }

        /// <summary>SYS text · color (the scene panel CockpitPanels follows the same rules).</summary>
        public void GetSysStatus(out string sys, out Color col) => SysStatus(out sys, out col);
        /// <summary>WEAPON SYSTEM body (Godot _build_weapon_text).</summary>
        public string WeaponSystemText => WeaponText();
        /// <summary>MAIN CONSOLE status, 3 lines (Godot _build_status_text).</summary>
        public string ConsoleStatusText => StatusText();
        /// <summary>AI status name · color (OFF / AUTO / ASSIST / EVADE).</summary>
        public string AiStateName => AiState();
        public Color AiStateColor => AiColor();

        string AiState()
        {
            if (bridge == null || !bridge.aiEnabled) return "OFF";
            if (bridge.IsEvading || ship.IsAiBoosting) return "EVADE";
            if (bridge.EffectiveAuthority > 0.05f) return "ASSIST";
            return "AUTO";
        }

        Color AiColor() => AiState() switch
        {
            "OFF" => new Color(0.6f, 0.6f, 0.6f, 0.3f),
            "ASSIST" => new Color(0.55f, 0.95f, 1f, 0.9f),
            "EVADE" => A(Warning, 0.55f + 0.45f * Mathf.Abs(Mathf.Sin(time * 8f))),
            _ => White,
        };

        /// <summary>SYS text · color of Godot player._build_crosshair_status.</summary>
        void SysStatus(out string sys, out Color col)
        {
            bool locked = targeting != null && Targetable.Valid(targeting.LockTarget);
            sys = locked ? "SYS: TARGET LOCKED" : targeting != null && targeting.LockHeld ? "SYS: SCANNING" : "SYS: STANDBY";
            int slots = weapons != null ? weapons.missileSlots : 6;
            if (targeting != null && targeting.IsGazeMissileSelect) sys = $"SYS: MSL GAZE {targeting.MissileLocks.Count}/{slots}";
            else if (targeting != null && targeting.CursorModeActive) sys = $"SYS: MSL TARGETING {targeting.MissileLocks.Count}/{slots}";
            else if (weapons != null && !weapons.IsFireMode && weapons.FindMeleeTarget(weapons.meleeLungeRange) != null) sys = "SYS: SWORD RANGE";
            else if (targeting != null && targeting.MissileLocks.Count > 0) sys = $"SYS: MSL LOCK {targeting.MissileLocks.Count}/{slots}";
            col = locked ? new Color(1f, 0.15f, 0.2f, 0.95f) : new Color(0.94f, 0.97f, 1f, 0.8f);
            if (priority != null && priority.Pending) sys = "SYS: AI PRIORITY ...";
            else if (priority != null && Time.time < prioritySysUntil && priority.IsShowing && Targetable.Valid(priority.Ranking[0]))
            {
                sys = $"SYS: AI PRIORITY #1 {priority.Ranking[0].Designation}";
                col = new Color(1f, 0.75f, 0.2f, 0.95f);
            }
            string ov = AiOverrideText();
            if (ov != "")
            {
                aiOverrideShown = ov;
                aiOverrideUntil = Time.time + 0.8f;
            }
            if (Time.time < aiOverrideUntil)
            {
                sys = "SYS: AI OVERRIDE - " + aiOverrideShown;
                col = new Color(1f, 0.75f, 0.2f, 0.6f + 0.4f * Mathf.Abs(Mathf.Sin(Time.time * 10f)));
            }
        }

        string AiOverrideText() => AiOverrideStatus.Text(ship, bridge);

        void DrawTopSide(float side)
        {
            float y = -topClusterY * h;
            var hc = new Vector2(0.131f * h * side, y);
            float hr = 0.033f * h;
            var big = HexPointy(hc, hr);
            FillG(big, FillC);
            Poly(big, Primary, LW, true);
            float s = hr * 0.27f;
            foreach (var off in new[] { new Vector2(-0.866f, -0.5f), new Vector2(0.866f, -0.5f), new Vector2(0, 1f) })
                Poly(HexPointy(hc + off * s, s * 0.88f), DimC, LW * 0.6f, true);
            float outer = 0.244f * h, shoulder = 0.192f * h, tip = 0.168f * h, hh = 0.0365f * h;
            var pent = new[]
            {
                new Vector2(outer * side, y - hh), new Vector2(shoulder * side, y - hh), new Vector2(tip * side, y),
                new Vector2(shoulder * side, y + hh), new Vector2(outer * side, y + hh),
            };
            FillG(pent, FillC);
            Poly(pent, Primary, LW, true);
            Chevron(new Vector2(0.19f * h * side, y), new Vector2(side, 0), 0.009f * h, 0.006f * h, White, LW);
        }

        void DrawTopCenter()
        {
            var c = new Vector2(0, -topClusterY * h);
            var hex = HexPointy(c, 0.017f * h);
            FillG(hex, FillC);
            Poly(hex, Primary, LW, true);
            foreach (float s in new[] { -1f, 1f })
                L(c + new Vector2(0.020f * h * s, -0.031f * h), c + new Vector2(0.015f * h * s, -0.022f * h), Primary, LW);
        }

        /// <summary>Warning arrows: always yellow, with a bigger red arrow underneath in the threat direction (blinking).</summary>
        void DrawWarningArrows()
        {
            bool top = false, bottom = false, left = false, right = false;
            foreach (var t in Targetable.All)
            {
                if (t.faction != Faction.Enemy || !t.IsAlive) continue;
                bool mine = t.IsMissile && t.Missile.target != null && t.Missile.target.transform == transform;
                if (!mine && (t.IsMissile || !targeting.IsIrstTracked(t) || Vector3.Distance(transform.position, t.Position) > threatRange)) continue;
                if (OnScreen(t.Position, out _)) continue;
                Vector3 c = (viewCamera != null ? viewCamera.transform : rig).InverseTransformPoint(t.Position);
                if (Mathf.Abs(c.x) > Mathf.Abs(c.y)) { if (c.x > 0f) right = true; else left = true; }
                else { if (c.y > 0f) top = true; else bottom = true; }
            }
            Arrow(new Vector2(0, -1), top);
            Arrow(new Vector2(1, 0), right);
            Arrow(new Vector2(0, 1), bottom);
            Arrow(new Vector2(-1, 0), left);
        }

        void Arrow(Vector2 dir, bool threat)
        {
            float dist = (dir.x == 0f ? warningArrowDistV : warningArrowDistH) * h;
            Vector2 c = dir * dist, inward = -dir;
            float halfSpan = 0.011f * h, depth = 0.008f * h;
            if (threat)
            {
                float pulse = 0.55f + 0.45f * Mathf.Sin(time * 10f);
                Chevron(c + dir * depth * 0.8f, inward, halfSpan * 1.9f, depth * 1.9f, Mul(Threat, pulse), LW + 2f * px);
            }
            Chevron(c, inward, halfSpan, depth, Warning, LW + 0.5f * px);
        }

        static Vector2[] HexPointy(Vector2 c, float r)
        {
            var p = new Vector2[6];
            for (int i = 0; i < 6; i++)
            {
                float a = (60f * i - 90f) * Mathf.Deg2Rad;
                p[i] = c + new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * r;
            }
            return p;
        }

        void Chevron(Vector2 c, Vector2 pointDir, float halfSpan, float depth, Color col, float width)
        {
            var perp = new Vector2(-pointDir.y, pointDir.x);
            var back = c - pointDir * depth * 0.5f;
            Poly(new[] { back + perp * halfSpan, c + pointDir * depth * 0.5f, back - perp * halfSpan }, col, width);
        }

        // ═════════════════════════════════════════════
        //  Target markers (target_markers.gd)
        // ═════════════════════════════════════════════
        /// <summary>World point → Godot coordinates (origin at screen center). true if on screen.</summary>
        /// <summary>
        /// Collimated: true if on screen. Cockpit (AR): switches the drawing target to the cube face containing the point and always returns true
        /// (360° — the next draw goes onto that face).
        /// </summary>
        bool OnScreen(Vector3 world, out Vector2 g)
        {
            g = Vector2.zero;
            if (IsCockpit)
            {
                Vector3 l = arRef.InverseTransformPoint(world);
                if (l.sqrMagnitude < 1e-6f) return false;
                if (arSlotMode)
                {
                    // attach a small face on the monitor sphere in that direction and draw around its origin
                    var sl = NextSlot();
                    float near = CockpitPanelsFactory.UiRadius - 0.03f;
                    sl.Place(l, markerMaxDepth > near ? Mathf.Clamp(l.magnitude, near, markerMaxDepth) : near);
                    Use(sl);
                    return true;
                }
                Use(faces[FaceOf(l)]);
            }
            if (!space.Project(world, out var p)) return false;
            g = new Vector2(p.x, -p.y);
            return IsCockpit || (Mathf.Abs(g.x) <= halfW && Mathf.Abs(g.y) <= hs * 0.5f);
        }

        /// <summary>Projects onto the current face as-is (second point of the same element — the face must not change).</summary>
        bool OnSameSurface(Vector3 world, out Vector2 g)
        {
            if (!IsCockpit) return OnScreen(world, out g);
            if (hud is HudSphereSlot sl) return sl.Project(world, out g);
            g = Vector2.zero;
            if (!space.Project(world, out var p)) return false;
            g = new Vector2(p.x, -p.y);
            return true;
        }

        /// <summary>Nose direction (Collimated: screen center, Cockpit: center of the front face).</summary>
        void UseFront()
        {
            if (IsCockpit) Use(faces[0]);
        }

        float DistScale(float dist)
        {
            float t = Mathf.Clamp01(Mathf.Log(Mathf.Max(dist, 1f) / 80f) / Mathf.Log(2000f / 80f));
            return Mathf.Lerp(2.6f, 0.8f, t);
        }

        void DrawMarkers()
        {
            if (targeting == null) return;
            var lockT = Targetable.Valid(targeting.LockTarget) ? targeting.LockTarget : null;
            float enemyLw = 1.2f * uiScale * px;
            var gazeCand = targeting.GazeMissileCandidate();
            float lockRange = weapons != null ? weapons.LockRange : 300f;
            bool blink = time % 0.4f < 0.26f;
            foreach (var t in Targetable.All)
            {
                if (t.faction != Faction.Enemy || !t.IsAlive) continue;
                float dist = Vector3.Distance(transform.position, t.Position);
                if (t.IsMissile)
                {
                    if (!OnScreen(t.Position, out var mp)) continue;
                    CountAr(t.Position);
                    bool incoming = t.Missile.target != null && t.Missile.target.transform == transform;
                    bool mLocked = t == lockT;
                    float s = 11f * uiScale * px * DistScale(dist) * (mLocked ? 1.2f : 1f);
                    Color col = incoming ? Incoming : MissileC, fill = incoming ? IncomingFill : A(MissileC, 0.4f);
                    if (incoming && !blink && !mLocked) { col.a *= 0.35f; fill.a *= 0.35f; }
                    FillG(RoundedTri(mp, s * 0.5f, s * 0.07f, true), fill);
                    Poly(Tri(mp, s, false), col, enemyLw, true);
                    int mr = priority != null ? priority.RankOf(t) : -1;
                    if (mr >= 0) Txt(mp + new Vector2(-s - 22f * uiScale * px, -s * 0.5f), $"P{mr + 1}", Fs(mr == 0 ? 13f : 11f), mr == 0 ? PriorityC : A(PriorityC, 0.7f));
                    int mmi = IndexOf(targeting.MissileLocks, t);
                    if (mmi >= 0) MissileLockMark(mp, s, mmi, dist, enemyLw);
                    else if (incoming || mLocked) TxtC(mp + new Vector2(0, s * 0.5f + 16f * uiScale * px), $"{dist:0}m", Fs(12f), col);
                    if (t == gazeCand) Corners(mp, s + 10f * uiScale * px, Spotted, enemyLw * 1.4f);   // the missile that gets locked when the lock button is pressed
                    continue;
                }
                if (!(targeting.IsIrstTracked(t) || t == lockT)) continue;
                if (!OnScreen(t.Position, out var p)) continue;
                CountAr(t.Position);
                bool locked = t == lockT;
                float r = 9f * uiScale * px * DistScale(dist) * (locked ? 1.2f : 1f);
                var l = t.GetComponent<EnemyLauncher>();
                bool detected = l != null ? l.Engaged : t.GetComponent<EnemyBot>()?.Engaged ?? false;
                float rOut = DrawEnemy(p, r, dist <= lockRange, detected, locked, enemyLw);
                if (locked) TxtC(p + new Vector2(0, rOut + 14f * uiScale * px), $"{dist:0}m", Fs(12f), Locked);
                int mi = IndexOf(targeting.MissileLocks, t);
                if (mi >= 0) MissileLockMark(p, rOut, mi, dist, enemyLw);
                if (t == gazeCand) Corners(p, rOut + 10f * uiScale * px, Spotted, enemyLw * 1.4f);   // the enemy that gets locked on click
                int pr = priority != null ? priority.RankOf(t) : -1;
                if (pr >= 0) Txt(p + new Vector2(-rOut - 22f * uiScale * px, -rOut), $"P{pr + 1}", Fs(pr == 0 ? 13f : 11f), pr == 0 ? PriorityC : A(PriorityC, 0.7f));
            }
        }

        static Vector2[] Tri(Vector2 c, float r, bool down)
        {
            var degs = down ? new[] { 90f, 210f, 330f } : new[] { 270f, 30f, 150f };
            var p = new Vector2[3];
            for (int i = 0; i < 3; i++) p[i] = c + new Vector2(Mathf.Cos(degs[i] * Mathf.Deg2Rad), Mathf.Sin(degs[i] * Mathf.Deg2Rad)) * r;
            return p;
        }

        static Vector2[] RoundedTri(Vector2 c, float r, float rc, bool down)
        {
            var degs = down ? new[] { 90f, 210f, 330f } : new[] { 270f, 30f, 150f };
            var pts = new List<Vector2>();
            foreach (var deg in degs)
            {
                float a = deg * Mathf.Deg2Rad;
                Vector2 cc = c + new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * (r - 2f * rc);
                for (int k = 0; k < 5; k++)
                {
                    float b = a - Mathf.PI / 3f + k * (Mathf.PI / 6f);
                    pts.Add(cc + new Vector2(Mathf.Cos(b), Mathf.Sin(b)) * rc);
                }
            }
            return pts.ToArray();
        }

        float DrawEnemy(Vector2 p, float r, bool inRange, bool detected, bool locked, float w)
        {
            float rOut = r;
            if (inRange)
            {
                var inner = Tri(p, r, true);
                if (locked) FillG(inner, A(EnemyIn, 0.2f));
                Poly(inner, EnemyIn, w, true);
                rOut = r * 1.5f;
                Poly(Tri(p, rOut, true), EnemyRing, w, true);
            }
            else
            {
                var inner = RoundedTri(p, r, r * 0.2f, true);
                if (locked) FillG(inner, A(EnemyOut, 0.2f));
                Poly(inner, EnemyOut, w, true);
            }
            if (detected)
            {
                float rBar = r * 2f, inr = rBar * 0.5f, halfLen = rBar * 0.866f * 0.78f;
                foreach (var deg in new[] { 270f, 30f, 150f })
                {
                    var nrm = new Vector2(Mathf.Cos(deg * Mathf.Deg2Rad), Mathf.Sin(deg * Mathf.Deg2Rad));
                    var mid = p + nrm * inr;
                    var tan = new Vector2(-nrm.y, nrm.x);
                    L(mid - tan * halfLen, mid + tan * halfLen, EnemyDetect, w * 1.3f);
                }
                rOut = rBar;
            }
            return rOut;
        }

        void Corners(Vector2 p, float b, Color col, float w)
        {
            float l = b * 0.4f;
            foreach (float sx in new[] { -1f, 1f })
                foreach (float sy in new[] { -1f, 1f })
                {
                    var c = p + new Vector2(b * sx, b * sy);
                    Poly(new[] { c - new Vector2(0, l * sy), c, c - new Vector2(l * sx, 0) }, col, w);
                }
        }

        void MissileLockMark(Vector2 p, float rOut, int idx, float dist, float enemyLw)
        {
            float k = uiScale * px, b = rOut + 5f * k;
            Corners(p, b, Locked, enemyLw * 1.4f);
            Txt(p + new Vector2(b + 3f * k, -b + 10f * k), $"M{idx + 1} {dist:0}m", Fs(11f), Locked);
        }

        // ═════════════════════════════════════════════
        //  Aiming X (aim_hex.gd + GazeReticle.draw_x)
        // ═════════════════════════════════════════════
        void DrawAim()
        {
            if (targeting == null || weapons == null) return;
            bool msl = weapons.Current == Weapon.Missile;
            if (msl)
            {
                var targets = new List<Targetable>(targeting.MissileLocks);
                if (Targetable.Valid(targeting.LockTarget) && !targets.Contains(targeting.LockTarget)) targets.Add(targeting.LockTarget);
                foreach (var t in targets)
                    if (Targetable.Valid(t) && OnScreen(t.Position, out var p)) DrawX(p, true, 0.8f);
                return;   // missiles have no auto-lock · search X
            }
            if (!targeting.LockHeld) return;
            if (targeting.IsGazeAiming) return;
            bool locked = Targetable.Valid(targeting.LockTarget);
            if (!locked)
            {
                UseFront();
                DrawX(Vector2.zero, false, 1.4f, 0.42f);   // searching: big X at screen center (nose)
                return;
            }
            if (msl || !targeting.HasLead) return;
            Vector2 pip;
            if (IsCockpit)
            {
                if (!OnScreen(targeting.LeadPoint, out pip)) return;   // the face with the lead point
            }
            else
            {
                if (!space.Project(targeting.LeadPoint, out var lp)) return;
                pip = new Vector2(lp.x, -lp.y);
            }
            if (OnSameSurface(targeting.LockTarget.Position, out var tp)) Dash(tp, pip, LeadDash, 1.5f * uiScale * px, 5f * uiScale * px);
            DrawX(pip, true, 0.8f);
        }

        void DrawX(Vector2 c, bool locked, float scaleMul, float innerMul = 0.42f)
        {
            float k = uiScale * px, r = XRadius * k * scaleMul;
            Color bar = locked ? XBarLocked : XBar, tick = locked ? XTickLocked : XTick;
            float thick = Mathf.Max(r * XBarThick, 2.5f * px);
            foreach (var deg in new[] { -135f, -45f, 45f, 135f })
            {
                var d = new Vector2(Mathf.Cos(deg * Mathf.Deg2Rad), Mathf.Sin(deg * Mathf.Deg2Rad));
                Cap(c + d * r * innerMul, c + d * r, bar, thick);
                Cap(c + d * r * innerMul, c + d * r, XBarInner, thick * 0.42f, false);
            }
            for (int i = 0; i < 8; i++)
            {
                var d = new Vector2(Mathf.Cos(45f * i * Mathf.Deg2Rad), Mathf.Sin(45f * i * Mathf.Deg2Rad));
                L(c + d * r * 0.1f, c + d * r * 0.2f, tick, Mathf.Max(1.2f * k, 1f * px));
            }
        }

        // ═════════════════════════════════════════════
        //  Gaze reticle (gaze_reticle.gd — Y shape, attaches to the target when locked)
        // ═════════════════════════════════════════════
        const float YBarInner = 0.34f, YTickInner = 0.11f, YTickOuter = 0.21f;

        void DrawGaze()
        {
            var g = targeting != null ? targeting.Gaze : null;
            if (g == null || !g.Held) return;
            float k = uiScale * px;
            if (!g.IsActive)
            {
                UseFront();
                if (!g.Suppressed) TxtC(new Vector2(0, -hs * 0.15f), "HMD NO SIGNAL", Fs(13f), new Color(1f, 0.1f, 0.15f, 1f));
                return;
            }
            // cockpit: GazeReticleView draws it directly on the spherical monitor (so it doesn't look angular at AR cube face borders)
            if (IsCockpit && (gazeView != null || (gazeView = GetComponent<GazeReticleView>()) != null)) return;
            Vector2 c;
            if (IsCockpit)
            {
                if (!OnScreen(arRef.position + g.AimDirection * 10000f, out c)) return;   // the face in the gaze direction (360°)
            }
            else
            {
                if (!space.ProjectDir(g.AimDirection, out var ap)) return;
                c = new Vector2(ap.x, -ap.y);
            }
            bool locked = g.IsSnapped;
            DrawY(c, locked, 1f);
            float r = XRadius * k;
            DrawHmdGauges(c, r);
            Color barCol = locked ? XBarLocked : XBar;
            Txt(c + new Vector2(r * 0.55f, r * 0.75f), locked ? "HMD LOCK" : "HMD", Fs(11f), locked ? A(barCol, 0.9f) : A(XTick, 0.8f));
            if (locked && space.ProjectDir(g.GazeDirection, out var gp))
                pen.Dot(gp, 2.5f * k, XTickLocked);   // real gaze position while the circle is attached to an enemy
        }

        /// <summary>Shared Y reticle: 3 rounded bars (top left · top right · bottom, 120°) + 6 radial ticks at the center.</summary>
        void DrawY(Vector2 c, bool locked, float scaleMul)
        {
            float k = uiScale * px, r = XRadius * k * scaleMul;
            Color bar = locked ? XBarLocked : XBar, tick = locked ? XTickLocked : XTick;
            float thick = Mathf.Max(r * XBarThick, 2.5f * px);
            foreach (var deg in new[] { -150f, -30f, 90f })
            {
                var d = new Vector2(Mathf.Cos(deg * Mathf.Deg2Rad), Mathf.Sin(deg * Mathf.Deg2Rad));
                Cap(c + d * r * YBarInner, c + d * r, bar, thick);
                Cap(c + d * r * YBarInner, c + d * r, XBarInner, thick * 0.42f, false);
            }
            for (int i = 0; i < 6; i++)
            {
                float a = (-90f + 60f * i) * Mathf.Deg2Rad;
                var d = new Vector2(Mathf.Cos(a), Mathf.Sin(a));
                L(c + d * r * YTickInner, c + d * r * YTickOuter, tick, Mathf.Max(1.5f * k, 1f * px));
            }
        }

        // ═════════════════════════════════════════════
        //  Top-right circular 3D map (hud_map.gd)
        // ═════════════════════════════════════════════
        void DrawMap()
        {
            float d = 240f * uiScale * px, margin = 24f * uiScale * px;
            DrawMap(new Vector2(halfW - margin - d * 0.5f, -hs * 0.5f + margin + d * 0.5f), d);
        }

        /// <summary>Circular 3D map — center c, diameter d (Godot coordinates).</summary>
        void DrawMap(Vector2 c, float d)
        {
            if (targeting == null) return;
            float R = d * 0.5f * 0.8f, tilt = 0.45f, range = targeting.irstRange;
            Color grid = new Color(0.92f, 0.95f, 1f, 0.3f), player = new Color(0.45f, 1f, 0.6f, 1f),
                contact = new Color(1f, 0.35f, 0.25f, 1f), lockedC = new Color(1f, 0.85f, 0.2f, 1f);
            // circular panel background + border (outline → core)
            FillG(Circle(c, d * 0.5f), MapBg);
            ArcG(c, d * 0.5f, A(HudPrimary, 0.5f), 2f * px);
            foreach (var kk in new[] { 1f, 0.66f, 0.33f }) Ellipse(c, R * kk, R * kk * tilt, grid);
            L(c + new Vector2(-R, 0), c + new Vector2(R, 0), grid, 1f * px);
            L(c + new Vector2(0, -R * tilt), c + new Vector2(0, R * tilt), grid, 1f * px);
            L(c, c + new Vector2(-R * 0.45f, -R * tilt * 0.9f), A(grid, 0.2f), 1f * px);
            L(c, c + new Vector2(R * 0.45f, -R * tilt * 0.9f), A(grid, 0.2f), 1f * px);
            FillG(new[] { c + new Vector2(0, -6f * px), c + new Vector2(4f * px, 4f * px), c + new Vector2(-4f * px, 4f * px) }, player);

            int n = 0;
            var lockT = targeting.LockTarget;
            foreach (var t in Targetable.All)
            {
                if (!t.IsEnemyShip || !t.IsAlive || !targeting.IsIrstTracked(t)) continue;
                n++;
                Vector3 l = transform.InverseTransformPoint(t.Position) / range;
                if (new Vector2(l.x, l.z).magnitude > 1f) continue;
                var b = c + new Vector2(l.x * R, -l.z * R * tilt);   // forward is up
                var top = b + new Vector2(0, -l.y * R * 0.8f);
                Color col = t == lockT ? lockedC : contact;
                L(b, top, A(col, 0.6f), 1f * px);
                pen.Dot(F(b), 1.5f * px, A(col, 0.6f));
                var sq = new[] { top + new Vector2(-3, -3) * px, top + new Vector2(3, -3) * px, top + new Vector2(3, 3) * px, top + new Vector2(-3, 3) * px };
                if (l.y >= 0f) FillG(sq, col);
                else Poly(sq, col, 1.5f * px, true);
            }
            var lab = new Color(grid.r, grid.g, grid.b, Mathf.Min(grid.a * 2.2f, 1f));
            TxtC(new Vector2(c.x, c.y - R - 4f * px), $"3D MAP  {range / 1000f:0.0} KM", Fs(11f), lab);
            TxtC(new Vector2(c.x, c.y + R + 14f * px), $"CONTACTS {n}", Fs(10f), A(grid, Mathf.Min(grid.a * 2f, 1f)));
        }

        static Vector2[] Circle(Vector2 c, float r, int n = 48)
        {
            var p = new Vector2[n];
            for (int i = 0; i < n; i++) p[i] = c + new Vector2(Mathf.Cos(Mathf.PI * 2f * i / n), Mathf.Sin(Mathf.PI * 2f * i / n)) * r;
            return p;
        }

        void Ellipse(Vector2 c, float rx, float ry, Color col)
        {
            var p = new Vector2[49];
            for (int i = 0; i < 49; i++) p[i] = c + new Vector2(Mathf.Cos(Mathf.PI * 2f * i / 48f) * rx, Mathf.Sin(Mathf.PI * 2f * i / 48f) * ry);
            Poly(p, col, 1f * px);
        }

        // ═════════════════════════════════════════════
        //  Bottom panels (hud.tscn Bottom: BRAINWAVE · MAIN CONSOLE · WEAPON SYSTEM) — not affected by ui_scale
        // ═════════════════════════════════════════════
        void DrawBottomPanels()
        {
            float total = halfW * 2f * bottomWidthRatio, sep = 12f * px, bottomY = hs * 0.5f - 8f * px;
            float unit = (total - sep * 2f) / (1f + 1.47f + 1f);
            float x0 = -total * 0.5f;
            var brain = new Rect(x0, bottomY - hs * 0.182f, unit, hs * 0.182f);
            var console = new Rect(brain.xMax + sep, bottomY - hs * 0.22f, unit * 1.47f, hs * 0.22f);
            var weapon = new Rect(console.xMax + sep, bottomY - hs * 0.182f, unit, hs * 0.182f);
            DrawBrainPanel(brain);
            DrawConsolePanel(console);
            DrawWeaponPanel(weapon);
        }

        int TitleFs => Mathf.RoundToInt(11f * px);
        int BodyFs => Mathf.RoundToInt(13f * px);
        int SmallFs => Mathf.RoundToInt(12f * px);

        void DrawBrainPanel(Rect brain)
        {
            string bio = ship.Bio.ToString().ToUpperInvariant();
            Color bioCol = ship.Bio == BioState.Panic ? HudRed : ship.Bio == BioState.Focus ? HudFocus : HudGreen;
            Panel(brain, bioCol);
            float m = 10f * px;
            int title = TitleFs, body = BodyFs, small = SmallFs;

            // BRAINWAVE
            Txt(new Vector2(brain.x + m, brain.y + m + title), "BRAINWAVE DISPLAYS", title, HudPrimary);
            Txt(new Vector2(brain.x + m, brain.y + m + title + body * 1.4f), $"<b><color=#{Hex(bioCol)}>{bio}</color></b>", body, HudPrimary);
            var vad = ship.bioVad;
            float waveTop = brain.y + m + title + body * 1.9f, waveBot = brain.yMax - m - small * 1.6f;
            DrawWave(new Rect(brain.x + m, waveTop, brain.width - m * 2f, Mathf.Max(waveBot - waveTop, 40f * px)));
            Txt(new Vector2(brain.x + m, brain.yMax - m), $"V {Bar(vad.x)}  A {Bar(vad.y)}  D {Bar(vad.z)}", Mathf.RoundToInt(11f * px), HudPrimary);
        }

        void DrawConsolePanel(Rect console)
        {
            Panel(console, A(HudPrimary, 0.5f));
            float m = 10f * px;
            int title = TitleFs, body = BodyFs, small = SmallFs;
            // MAIN CONSOLE
            Txt(new Vector2(console.x + m, console.y + m + title), "MAIN CONSOLE", title, HudPrimary);
            float sy = console.y + m + title + body * 1.3f;
            Txt(new Vector2(console.x + m, sy), StatusText(), body, HudPrimary, TextAnchor.UpperLeft, console.width - m * 2f);
            float sepY = sy + body * 4.2f;
            L(new Vector2(console.x + m, sepY), new Vector2(console.xMax - m, sepY), new Color(0.35f, 0.95f, 1f, 0.4f), 1f * px);
            Txt(new Vector2(console.x + m, sepY + small * 0.6f), string.Join("\n", logLines), small, HudPrimary, TextAnchor.UpperLeft, console.width - m * 2f);
        }

        void DrawWeaponPanel(Rect weapon)
        {
            Panel(weapon, A(HudPrimary, 0.5f));
            float m = 10f * px;
            int title = TitleFs, body = BodyFs, small = SmallFs;
            // WEAPON SYSTEM
            Txt(new Vector2(weapon.x + m, weapon.y + m + title), "WEAPON SYSTEM", title, HudPrimary);
            Txt(new Vector2(weapon.x + m, weapon.y + m + title + body * 0.3f), WeaponText(), small, HudPrimary, TextAnchor.UpperLeft, weapon.width - m * 2f);
        }

        /// <summary>Panel = translucent rounded background + 2-pass border (hud.gd _setup_panel).</summary>
        void Panel(Rect r, Color border)
        {
            var pts = RoundRect(r, 10f * px);
            FillG(pts, PanelBg);
            Poly(pts, border, 2f * px, true);
        }

        static Vector2[] RoundRect(Rect r, float rad, int seg = 4)
        {
            var p = new List<Vector2>();
            var corners = new[] { (new Vector2(r.xMax - rad, r.y + rad), -90f), (new Vector2(r.xMax - rad, r.yMax - rad), 0f),
                                  (new Vector2(r.x + rad, r.yMax - rad), 90f), (new Vector2(r.x + rad, r.y + rad), 180f) };
            foreach (var (c, start) in corners)
                for (int i = 0; i <= seg; i++)
                {
                    float a = (start + 90f * i / seg) * Mathf.Deg2Rad;
                    p.Add(c + new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * rad);
                }
            return p.ToArray();
        }

        static string Bar(float v)
        {
            int n = Mathf.Clamp(Mathf.RoundToInt(v * 5f), 0, 5);
            return new string('#', n) + new string('-', 5 - n);
        }

        static string Hex(Color c) => ColorUtility.ToHtmlStringRGB(c);

        /// <summary>Godot player._build_status_text.</summary>
        string StatusText()
        {
            string boost = ship.IsBoosting ? $"<color=#ffaa33>OVERDRIVE {ship.BoostTimeLeft:0.0}s</color>" : $"BOOST {ship.BoostTimeLeft:0.0}s";
            float hullPct = hull != null ? hull.Hull / hull.maxHull * 100f : 100f;
            string hullCol = hullPct > 60f ? "#77ff99" : hullPct > 30f ? "#ffcc44" : "#ff4433";
            int contacts = 0;
            float nearest = float.PositiveInfinity;
            if (targeting != null)
                foreach (var t in targeting.IrstTracked)
                {
                    contacts++;
                    nearest = Mathf.Min(nearest, Vector3.Distance(transform.position, t.Position));
                }
            string nilS = nil == null ? "-" : nil.Online ? $"<color=#77ff99>ON</color> {nil.LastRttMs:0}ms" : "<color=#ffcc44>OFF</color>";
            string fbwS = fbw != null ? fbw.Status : "MANUAL";
            var fm = GetComponent<FbwModeController>();
            if (fm != null && fm.isActiveAndEnabled)
                fbwS = $"{fm.Mode.ToString().ToUpperInvariant()}/{(fm.AiSystemsEnabled ? fm.EffectiveLayer.Label() : "AI OFF")}" +
                       (fm.GroundSkimActive ? " <color=#ffb840>SKIM</color>" : "") +
                       (fm.PitchLocked ? " <color=#ffb840>PITCH-LOCK</color>" : fm.PitchAtLimit ? " PITCH-LIM" : "") +
                       (fm.PanicEvasionActive ? " <color=#ff4433>PANIC-EVADE</color>" : "") + $" {fbwS}";
            return $"HULL <color={hullCol}>{Mathf.RoundToInt(hullPct)}%</color>   SPD {ship.Speed:0.0} m/s   ALT {AltText("-")}\n" +
                   $"BIO {ship.Bio.ToString().ToUpperInvariant()} x{ship.Bio.ThrustMultiplier():0.0}   {boost}   FBW {fbwS}\n" +
                   $"CONTACTS {contacts}   NEAR {(float.IsInfinity(nearest) ? "-" : $"{nearest:0}m")}   NIL {nilS}";
        }

        /// <summary>Godot player._build_weapon_text.</summary>
        string WeaponText()
        {
            if (weapons == null) return "";
            var w = weapons;
            var sb = new StringBuilder();
            string[] names = { "VULCAN", "RAILGUN", "MISSILE", "CANNON" };
            for (int i = 0; i < ShipWeapons.WeaponCount; i++)
            {
                string st;
                switch ((Weapon)i)
                {
                    case Weapon.Gun:
                        st = w.GunOverheatLeft > 0f ? $"<color=#ff5533>OVERHEAT {w.GunOverheatLeft:0.0}s</color>"
                            : $"HEAT <color={(w.GunHeat < 0.6f ? "#77ff99" : w.GunHeat < 0.85f ? "#ffcc44" : "#ff7733")}>{Mathf.RoundToInt(w.GunHeat * 100f)}%</color>";
                        break;
                    case Weapon.Rifle:
                        st = w.RifleReloadLeft > 0f ? $"<color=#ff7733>RELOAD {w.RifleReloadLeft:0.0}s</color>" : $"{w.RifleAmmo}/{w.rifleMagazineSize} <color=#77ff99>READY</color>";
                        break;
                    case Weapon.Cannon:
                        st = w.CannonReloadLeft > 0f ? $"<color=#ff7733>LOADING {w.CannonReloadLeft:0.0}s</color>" : "120mm HE <color=#77ff99>READY</color>";
                        break;
                    default:
                        int ready = 0;
                        foreach (var v in w.MissileSlotStates()) if (v >= 1f) ready++;
                        st = $"{w.MissilesLeft}/{w.missileTotal}  RDY {ready}/{w.missileSlots}";
                        break;
                }
                string row = $"[{i + 1}] {names[i],-7} {st}";
                sb.AppendLine(i == (int)w.Current ? $"<b><color=#ffffff>> {row}</color></b>" : $"<color=#6a9aa0>  {row}</color>");
            }
            sb.AppendLine($"[LMB] {(w.IsFireMode ? "<color=#ff5544>FIRE</color>" : "<color=#77ddff>SWORD</color>")}");
            string lockS = "-";
            if (targeting != null && Targetable.Valid(targeting.LockTarget))
                lockS = $"<color=#ff5544>{targeting.LockTarget.Designation} {Vector3.Distance(transform.position, targeting.LockTarget.Position):0}m</color>";
            else if (targeting != null && targeting.LockHeld && w.Current != Weapon.Missile) lockS = "SCANNING";
            sb.AppendLine($"RNG   {w.RangeOf(w.Current):0}m  VEL {w.BulletSpeed:0}");
            sb.AppendLine($"LOCK  {lockS}");
            sb.Append($"MSL   LOCKS {(targeting != null ? targeting.MissileLocks.Count : 0)}/{w.missileSlots}{(targeting != null && targeting.CursorModeActive ? "  <color=#ffcc44>CURSOR</color>" : "")}");
            return sb.ToString();
        }

        // ── Brainwave waveform (hud_wave.gd) ──
        void UpdateWave(float dt)
        {
            string st = ship != null ? ship.Bio.ToString().ToUpperInvariant() : "CALM";
            (float freq, float amp, float noise, Color col) prof = st switch
            {
                "FOCUS" => (3.5f, 0.6f, 0.12f, new Color(0.65f, 0.85f, 1f, 0.85f)),
                "PANIC" => (7f, 0.95f, 0.45f, new Color(1f, 0.25f, 0.2f, 1f)),
                _ => (1.2f, 0.45f, 0.05f, new Color(0.6f, 1f, 0.72f, 0.85f)),
            };
            float arousal = ship != null ? Mathf.Clamp01(ship.bioVad.y) : 0.2f;
            float k = 1f - Mathf.Exp(-4f * dt);
            waveFreq = Mathf.Lerp(waveFreq, prof.freq, k);
            waveAmp = Mathf.Lerp(waveAmp, prof.amp * (0.7f + 0.6f * arousal), k);
            waveNoise = Mathf.Lerp(waveNoise, prof.noise, k);
            waveColor = Color.Lerp(waveColor, prof.col, k);
            wavePhase += dt * waveFreq * Mathf.PI * 2f;
            float v = Mathf.Sin(wavePhase) * 0.7f + Mathf.Sin(wavePhase * 2.3f + 1.1f) * 0.3f;
            v += Random.Range(-1f, 1f) * waveNoise;
            if (st == "PANIC" && Random.value < 0.06f) v += Random.Range(-1.5f, 1.5f);
            System.Array.Copy(wave, 1, wave, 0, WaveSamples - 1);
            wave[WaveSamples - 1] = Mathf.Clamp(v * waveAmp, -1f, 1f);
        }

        void DrawWave(Rect r)
        {
            float mid = r.y + r.height * 0.5f;
            L(new Vector2(r.x, mid), new Vector2(r.xMax, mid), A(waveColor, 0.2f), 1f * px);
            var pts = new Vector2[WaveSamples];
            for (int i = 0; i < WaveSamples; i++) pts[i] = new Vector2(r.x + r.width * i / (WaveSamples - 1f), mid - wave[i] * r.height * 0.5f * 0.9f);
            Poly(pts, waveColor, 1.5f * px);
        }

        // ═════════════════════════════════════════════
        //  Cockpit left · right panels, tunnel vision gauge, AR threat bearings (elements new in the cockpit layout)
        // ═════════════════════════════════════════════
        void CountAr(Vector3 world)
        {
            if (IsCockpit) ArMarkerCounts[FaceOf(arRef.InverseTransformPoint(world))]++;
        }

        /// <summary>Vertically stacked cells (top..bottom split by the weights ratio).</summary>
        static Rect[] Stack(float[] weights, float x, float width, float top, float bottom, float gap)
        {
            float sum = 0f;
            foreach (var w in weights) sum += w;
            float avail = bottom - top - gap * (weights.Length - 1), y = top;
            var r = new Rect[weights.Length];
            for (int i = 0; i < weights.Length; i++)
            {
                float hh = avail * weights[i] / sum;
                r[i] = new Rect(x, y, width, hh);
                y += hh + gap;
            }
            return r;
        }

        void HBar(float x0, float x1, float y, float w, float fill, Color col, bool active)
        {
            L(new Vector2(x0, y), new Vector2(x1, y), A(White, 0.14f), w);
            fill = Mathf.Clamp01(fill);
            if (fill > 0.005f) L(new Vector2(x0, y), new Vector2(Mathf.Lerp(x0, x1, fill), y), DimIf(col, active), w);
        }

        /// <summary>Left: BRAINWAVE · EEG 4CH · AI intervention authority · thrust · MAIN CONSOLE.</summary>
        void DrawLeftPanel()
        {
            float m = 8f * px, gap = 6f * px;
            var rs = Stack(new[] { 104f, 96f, 88f, 70f, 150f }, -halfW + m, halfW * 2f - m * 2f, -hs * 0.5f + m, hs * 0.5f - m, gap);
            DrawBrainPanel(rs[0]);
            DrawEegPanel(rs[1]);
            DrawAiPanel(rs[2]);
            DrawThrustPanel(rs[3]);
            DrawConsolePanel(rs[4]);
        }

        /// <summary>Right: 3D map · RWR · WEAPON SYSTEM.</summary>
        void DrawRightPanel()
        {
            float m = 8f * px;
            float d = Mathf.Min((halfW * 2f - m * 3f) * 0.5f, hs * 0.46f);
            float top = -hs * 0.5f + m;
            DrawMap(new Vector2(-halfW + m + d * 0.5f, top + d * 0.5f), d);
            DrawRwr(new Vector2(halfW - m - d * 0.5f, top + d * 0.5f), d);
            float wy = top + d + m;
            DrawWeaponPanel(new Rect(-halfW + m, wy, halfW * 2f - m * 2f, hs * 0.5f - m - wy));
        }

        /// <summary>EEG 4-channel state (UDP 5007 passive BCI: panic · relax · load · soft readiness).</summary>
        void DrawEegPanel(Rect r)
        {
            bool on = bci != null && bci.IsActive;
            Panel(r, on && bci.Panic >= 0.6f ? A(HudRed, 0.8f) : A(HudPrimary, 0.5f));
            float m = 10f * px;
            int title = TitleFs, small = SmallFs;
            string link = bci == null ? "<color=#8a929c>NO RECEIVER</color>"
                : !bci.Online ? "<color=#ffcc44>LINK OFF</color>"
                : ship.manualBioOverride ? "<color=#ffcc44>LINK</color> SIM"
                : bci.Calibrated ? "<color=#77ff99>LINK</color> CAL" : "<color=#ffcc44>LINK</color> UNCAL";
            Txt(new Vector2(r.x + m, r.y + m + title), "EEG 4CH", title, HudPrimary);
            Txt(new Vector2(r.xMax - m, r.y + m + title), link, title, HudPrimary, TextAnchor.LowerRight, r.width);
            float ready = layers != null ? layers.EegReadiness() : bci != null ? bci.SoftReadiness : 0f;
            var rows = new (string name, float v, Color c)[]
            {
                ("PANIC", bci != null ? bci.Panic : 0f, HudRed),
                ("RELAX", bci != null ? bci.Relax : 0f, HudGreen),
                ("LOAD", bci != null ? bci.Load : 0f, HudFocus),
                ("READY", ready, Warning),
            };
            float y0 = r.y + m + title + 6f * px, rowH = (r.yMax - m - y0) / rows.Length;
            float bx0 = r.x + m + 58f * px, bx1 = r.xMax - m - 42f * px;
            for (int i = 0; i < rows.Length; i++)
            {
                float yc = y0 + rowH * (i + 0.5f);
                Color tc = DimIf(HudPrimary, on);
                Txt(new Vector2(r.x + m, yc + small * 0.35f), rows[i].name, small, tc);
                HBar(bx0, bx1, yc, 7f * px, on ? rows[i].v : 0f, rows[i].c, on);
                Txt(new Vector2(r.xMax - m, yc + small * 0.35f), on ? $"{rows[i].v:0.00}" : "--", small, tc, TextAnchor.LowerRight, 120f * px);
            }
        }

        /// <summary>AI intervention authority (TacticalAssistBridge effective authority · cap) + intervention layers L1~L4.</summary>
        void DrawAiPanel(Rect r)
        {
            string st = AiState();
            Color ac = AiColor();
            Panel(r, st == "EVADE" ? A(Warning, 0.8f) : A(HudPrimary, 0.5f));
            float m = 10f * px;
            int title = TitleFs, small = SmallFs;
            Txt(new Vector2(r.x + m, r.y + m + title), "AI OVERRIDE AUTHORITY", title, HudPrimary);
            Txt(new Vector2(r.xMax - m, r.y + m + title), $"<b><color=#{Hex(ac)}>{st}</color></b>", title, HudPrimary, TextAnchor.LowerRight, r.width);

            bool aiOn = bridge != null && bridge.aiEnabled;
            float auth = bridge != null ? bridge.EffectiveAuthority : 0f, cap = bridge != null ? bridge.maxAuthority : 0f;
            float y1 = r.y + m + title + 12f * px;
            float bx0 = r.x + m, bx1 = r.xMax - m - 46f * px;
            HBar(bx0, bx1, y1, 9f * px, auth, A(ac, 1f), aiOn);
            float cx = Mathf.Lerp(bx0, bx1, cap);
            L(new Vector2(cx, y1 - 8f * px), new Vector2(cx, y1 + 8f * px), Warning, 1.5f * px);   // cap tick
            Txt(new Vector2(r.xMax - m, y1 + small * 0.35f), aiOn ? $"{auth * 100f:0}%" : "OFF", small, HudPrimary, TextAnchor.LowerRight, 120f * px);

            // L1 ~ L4 lamps: border = layer on, fill = rationale present now
            float ly = y1 + 12f * px, lh = 16f * px, lgap = 5f * px, lw = (r.width - m * 2f - lgap * 3f) / 4f;
            var lamps = new (string name, bool on, bool active)[]
            {
                ("L1 EEG", layers != null && layers.eegHard, layers != null && layers.HardBasis() != ""),
                ("L2 LATCH", layers != null && layers.eegLatch, layers != null && layers.eegLatch && bci != null && bci.OverrideLatched),
                ("L3 SOFT", layers != null && layers.eegSoft, layers != null && layers.EegReadiness() > 0.05f),
                ("L4 FREEZE", layers != null && layers.pilotFreeze, layers != null && layers.PilotUnresponsive()),
            };
            int lfs = Mathf.RoundToInt(10f * px);
            for (int i = 0; i < lamps.Length; i++)
            {
                float x0 = r.x + m + i * (lw + lgap);
                var box = new[] { new Vector2(x0, ly), new Vector2(x0 + lw, ly), new Vector2(x0 + lw, ly + lh), new Vector2(x0, ly + lh) };
                if (lamps[i].active && aiOn) FillG(box, A(Warning, 0.55f));
                Poly(box, lamps[i].on && aiOn ? A(White, 0.8f) : A(White, 0.14f), 1.2f * px, true);
                TxtC(new Vector2(x0 + lw * 0.5f, ly + lh * 0.5f + lfs * 0.38f), lamps[i].name, lfs, lamps[i].on && aiOn ? HudPrimary : A(HudPrimary, 0.35f));
            }
            string ov = AiOverrideText();
            string basis = ov != "" ? $"<color=#ffbf33>OVERRIDE  {ov}</color>"
                : bridge != null && !string.IsNullOrEmpty(bridge.TaskLabel) ? $"TASK  {bridge.TaskLabel}" : "<color=#8a929c>PILOT PRIORITY</color>";
            Txt(new Vector2(r.x + m, Mathf.Min(ly + lh + small * 1.3f, r.yMax - m * 0.5f)), basis, small, HudPrimary, TextAnchor.LowerLeft, r.width - m * 2f);
        }

        /// <summary>Thrust (FBW force / max) · speed (/ effective limit) · boost.</summary>
        void DrawThrustPanel(Rect r)
        {
            Panel(r, ship.IsBoosting || ship.IsAiBoosting ? A(Warning, 0.8f) : A(HudPrimary, 0.5f));
            float m = 10f * px;
            int title = TitleFs, small = SmallFs;
            Txt(new Vector2(r.x + m, r.y + m + title), "THRUST", title, HudPrimary);
            Txt(new Vector2(r.xMax - m, r.y + m + title), $"BIO x{ship.Bio.ThrustMultiplier():0.0}   FBW {ship.FbwStatus}", title, HudPrimary, TextAnchor.LowerRight, r.width);
            float thr = 0f;
            if (fbw != null && fbw.IsActive)
            {
                var f = fbw.LastOutput.force_body;
                thr = Mathf.Sqrt(f.x * f.x + f.y * f.y + f.z * f.z) / Mathf.Max(fbw.thrustForce * fbw.mainThrustRatio, 0.01f);
            }
            float lim = Mathf.Max(ship.EffectiveSpeedLimit, 1f);
            float y0 = r.y + m + title + 4f * px, rowH = (r.yMax - m - y0) / 3f;
            float bx0 = r.x + m + 44f * px, bx1 = r.xMax - m - 74f * px;
            float ya = y0 + rowH * 0.5f, yb = y0 + rowH * 1.5f, yc = y0 + rowH * 2.5f;
            Txt(new Vector2(r.x + m, ya + small * 0.35f), "THR", small, HudPrimary);
            HBar(bx0, bx1, ya, 7f * px, thr, thr > 0.95f ? Warning : White, fbw != null && fbw.IsActive);
            Txt(new Vector2(r.xMax - m, ya + small * 0.35f), fbw != null && fbw.IsActive ? $"{Mathf.Clamp01(thr) * 100f:0}%" : "MAN", small, HudPrimary, TextAnchor.LowerRight, 140f * px);
            Txt(new Vector2(r.x + m, yb + small * 0.35f), "SPD", small, HudPrimary);
            HBar(bx0, bx1, yb, 7f * px, ship.Speed / lim, ship.Speed > lim * 1.02f ? Warning : HudFocus, true);
            Txt(new Vector2(r.xMax - m, yb + small * 0.35f), $"{ship.Speed:0}/{lim:0}", small, HudPrimary, TextAnchor.LowerRight, 140f * px);
            string boost = ship.IsAiBoosting ? "<color=#ffaa33>AI EVADE BOOST</color>"
                : ship.IsBoosting ? $"<color=#ffaa33>OVERDRIVE {ship.BoostTimeLeft:0.0}s</color>" : $"BOOST {ship.BoostTimeLeft:0.0}s";
            Txt(new Vector2(r.x + m, yc + small * 0.35f), boost, small, HudPrimary, TextAnchor.LowerLeft, r.width - m * 2f);
        }

        ThreatManager rwrThreats;
        Targetable rwrSelf;

        /// <summary>RWR — bearings of missiles aimed at me (MANPADS = "IR") · enemies that detected me (engaged) · AAA radars ("AAA") · IRST contacts (up = nose, closer toward the center).</summary>
        void DrawRwr(Vector2 c, float d)
        {
            FillG(Circle(c, d * 0.5f), MapBg);
            ArcG(c, d * 0.5f, A(HudPrimary, 0.5f), 2f * px);
            float R = d * 0.5f * 0.8f;
            Color grid = new Color(0.92f, 0.95f, 1f, 0.3f), lockedC = new Color(1f, 0.85f, 0.2f, 1f);
            ArcG(c, R, grid, 1f * px);
            ArcG(c, R * 0.5f, A(grid, 0.2f), 1f * px);
            for (int k = 0; k < 12; k++)
            {
                float a = k * 30f * Mathf.Deg2Rad;
                var dir = new Vector2(Mathf.Sin(a), -Mathf.Cos(a));
                L(c + dir * R * (k % 3 == 0 ? 0.86f : 0.93f), c + dir * R, grid, 1f * px);
            }
            Chevron(c, new Vector2(0, -1), 5f * px, 6f * px, new Color(0.45f, 1f, 0.6f, 1f), 1.5f * px);

            float range = targeting != null ? targeting.irstRange : 2000f;
            var lockT = targeting != null ? targeting.LockTarget : null;
            bool blink = time % 0.4f < 0.26f;
            int fs = Fs(11f), nMsl = 0, n = 0;
            if (rwrThreats == null) rwrThreats = ThreatManager.Of(this);
            if (rwrSelf == null) rwrSelf = Targetable.Of(this);
            foreach (var t in Targetable.All)
            {
                if (t.faction != Faction.Enemy || !t.IsAlive) continue;
                bool mine = t.IsMissile && t.Missile.target != null && t.Missile.target.transform == transform;
                if (t.IsMissile && !mine) continue;
                if (mine && !RwrSymbols.MissileShown(t.Missile, rwrThreats)) continue;   // MANPADS: no warning until IRST picks up the plume
                bool engaged = false, aaa = false, aaaLock = false;
                if (!t.IsMissile)
                {
                    if (RwrSymbols.IsPassive(t)) continue;                              // MANPADS gunner: passive
                    if (RwrSymbols.TryAaa(t, transform.position, rwrSelf, out bool aaaShow, out aaaLock))
                    {
                        if (!aaaShow) continue;                                         // optical mode · out of range: silent
                        aaa = true;
                        engaged = aaaLock;
                    }
                    else
                    {
                        var l0 = t.GetComponent<EnemyLauncher>();
                        engaged = l0 != null ? l0.Engaged : t.GetComponent<EnemyBot>()?.Engaged ?? false;
                        if (!engaged && (targeting == null || !targeting.IsIrstTracked(t))) continue;
                    }
                }
                Vector3 l = transform.InverseTransformPoint(t.Position);
                float dist = l.magnitude;
                if (!t.IsMissile && !aaa && dist > range) continue;
                float az = Mathf.Atan2(l.x, l.z);
                float rr = R * Mathf.Lerp(0.22f, 1f, Mathf.Clamp01(dist / range));
                Vector2 p = c + new Vector2(Mathf.Sin(az), -Mathf.Cos(az)) * rr;
                float s = 8f * px;
                var diamond = new[] { p + new Vector2(0, -s), p + new Vector2(s, 0), p + new Vector2(0, s), p + new Vector2(-s, 0) };
                if (mine)
                {
                    nMsl++;
                    Color mc = blink ? Incoming : A(Incoming, 0.35f);
                    Poly(diamond, mc, 1.6f * px, true);
                    TxtC(p + new Vector2(0, fs * 0.36f), RwrSymbols.MissileLabel(t.Missile), fs, mc);
                    continue;
                }
                n++;
                if (aaa)
                {
                    Color ac = aaaLock ? (blink ? Incoming : A(Incoming, 0.35f)) : EnemyRing;
                    if (aaaLock) Poly(diamond, ac, 1.3f * px, true);
                    TxtC(p + new Vector2(0, fs * 0.36f), RwrSymbols.Aaa, fs, ac);
                    continue;
                }
                Color col = t == lockT ? lockedC : engaged ? EnemyRing : EnemyOut;
                if (engaged) Poly(diamond, col, 1.3f * px, true);
                TxtC(p + new Vector2(0, fs * 0.36f), t.kind == ContactKind.Launcher ? "L" : "B", fs, col);
            }
            var lab = new Color(grid.r, grid.g, grid.b, Mathf.Min(grid.a * 2.2f, 1f));
            TxtC(new Vector2(c.x, c.y - R - 4f * px), "RWR", Fs(11f), lab);
            if (nMsl > 0) TxtC(new Vector2(c.x, c.y + R + 14f * px), $"MSL x{nMsl}", Fs(10f), blink ? HudRed : A(HudRed, 0.4f));
            else TxtC(new Vector2(c.x, c.y + R + 14f * px), $"THREATS {n}", Fs(10f), A(grid, Mathf.Min(grid.a * 2f, 1f)));
        }

        /// <summary>G readout (lower part of the center panel).</summary>
        void DrawGLoad()
        {
            if (cockpit == null) return;
            float g = cockpit.GLoad;
            float y = 0.40f * h, x1 = 0.13f * h;
            int fs = Fs(10f);
            Txt(new Vector2(x1 + 6f * px, y + fs * 0.35f), $"G {g:0.0}", fs, g >= cockpit.gOnset ? Warning : DimC, TextAnchor.LowerLeft, 200f * px);
        }

        /// <summary>
        /// AR threat bearings: 4 Godot warning arrows (yellow) on a ring around the nose + for each threat beyond arBearingMinDeg from the nose,
        /// an arrow pointing at its true bearing (including overhead · behind) (missiles = blinking red).
        /// </summary>
        void DrawThreatBearingsAr()
        {
            UseFront();
            ArBearingArrows = 0;
            Arrow(new Vector2(0, -1), false);
            Arrow(new Vector2(1, 0), false);
            Arrow(new Vector2(0, 1), false);
            Arrow(new Vector2(-1, 0), false);
            if (targeting == null) return;
            float pulse = 0.55f + 0.45f * Mathf.Sin(time * 10f);
            foreach (var t in Targetable.All)
            {
                if (t.faction != Faction.Enemy || !t.IsAlive) continue;
                bool mine = t.IsMissile && t.Missile.target != null && t.Missile.target.transform == transform;
                if (!mine && (t.IsMissile || !targeting.IsIrstTracked(t) || Vector3.Distance(transform.position, t.Position) > threatRange)) continue;
                Vector3 l = arRef.InverseTransformPoint(t.Position);
                if (Vector3.Angle(Vector3.forward, l) < arBearingMinDeg) continue;
                var dir = new Vector2(l.x, -l.y);
                dir = dir.sqrMagnitude < 1e-4f ? new Vector2(0, 1) : dir.normalized;   // directly behind → down
                Vector2 c = dir * warningArrowDistH * h * 1.15f;
                Color col = mine ? Mul(Threat, pulse) : Warning;
                Chevron(c, dir, 0.011f * h * 1.6f, 0.008f * h * 1.6f, col, LW + (mine ? 2f : 1f) * px);
                string lab = (mine ? "MSL " : "") + $"{l.magnitude:0}m" + (l.z < 0f ? " 6" : "");   // 6 = behind (6 o'clock)
                TxtC(c + dir * 0.02f * h + new Vector2(0, Fs(10f) * 0.35f), lab, Fs(10f), col);
                ArBearingArrows++;
            }
        }

        // ═════════════════════════════════════════════
        //  Warnings · hits (hud.gd)
        // ═════════════════════════════════════════════
        void DrawMissileWarning()
        {
            int n = targeting != null ? targeting.IncomingCount() : 0;
            if (n <= 0 || time % 0.5f >= 0.32f) return;
            float k = uiScale * px;
            TxtC(new Vector2(0, -hs * 0.5f + 62f * k + 26f * k), n == 1 ? "!! MISSILE WARNING !!" : $"!! MISSILE WARNING x{n} !!", Fs(22f, 10), HudRed);
        }

        void DrawDamageFlash()
        {
            if (damageFlash <= 0.001f) return;
            var c = new Color(1f, 0.1f, 0.05f, damageFlash);
            pen.FillRect(new Vector2(-halfW, -hs * 0.5f), new Vector2(halfW, hs * 0.5f), c);
        }


        static int IndexOf(IReadOnlyList<Targetable> list, Targetable t)
        {
            for (int i = 0; i < list.Count; i++) if (list[i] == t) return i;
            return -1;
        }
    }
}
