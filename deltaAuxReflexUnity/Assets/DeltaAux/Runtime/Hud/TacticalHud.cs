using System.Collections.Generic;
using System.Text;
using DeltaAux.AI;
using DeltaAux.Combat;
using DeltaAux.Flight;
using UnityEngine;

namespace DeltaAux.Hud
{
    /// <summary>
    /// 전술 HUD — Godot hud/ (hud.gd · hud_center.gd · target_markers.gd · aim_hex.gd · hud_map.gd · hud_wave.gd)를
    /// 같은 치수 · 색 · 모양으로 옮긴 것. 기체 고정 · 50 m 시준형 월드 공간 캔버스에 그린다 (VR · 데스크톱 공용).
    ///
    ///   중앙: 좌우 곡선 피치 테이프 + 육각 포인터, 이중 헤딩 레일, 롤 링(초록 수평 눈금), 상단 오각형 · 벌집 육각형,
    ///         계기 통합 십자선(고도 · 속도 · MAX · 미사일 6칸 · 발칸 열 · 라이플 잔탄 · AI 상태 선 · SYS),
    ///         경보 화살표 4개 (위협 시 큰 빨간 화살표)
    ///   마커: 적 ▽ (사거리 밖 둥근 / 안 각진 + 빨간 테두리 / 교전 막대 / 락온 채움 + 거리), 미사일 락온 괄호 + M번호,
    ///         적 미사일 △ + 내접 ▽, AI 우선순위 P1 P2, 조준 X자 (탐색 · 리드 · 미사일 락온)
    ///   주변: 우상단 원형 3D 맵, 하단 BRAINWAVE · MAIN CONSOLE · WEAPON SYSTEM 패널, 미사일 경보, 피격 플래시
    ///
    /// 단위: Godot은 화면 픽셀 · "화면 높이 대비 비율"로 그렸다. 여기서는 기준 FOV(80°) 화면 높이를 h 단위로 두고
    /// 같은 비율을 쓴다 → 데스크톱 FOV 80에서 Godot 화면과 같은 비율. 내부 계산은 Godot 좌표(y 아래가 +).
    ///
    /// layout = Cockpit (전방위 모니터 콕핏, CockpitDisplay 필요) — 모든 UI가 360° 모니터 위에만 뜬다.
    /// 같은 그리기 코드를 대상만 바꿔 쓴다:
    ///   중앙     피치 테이프 · 헤딩 레일 · 롤 링 · 계기 십자선(무장 · 탄약 · 과열) · SYS · 미사일 경보 · 터널비전/G 게이지
    ///            → 모니터 정면에 실제 각도 1:1 (Godot 화면과 같은 크기, AR 앞면에 함께)
    ///   좌측 창  BRAINWAVE · EEG 4CH(PANIC/RELAX/LOAD/READY) · AI 개입 권한(L1~L4) · 추력/속도 · MAIN CONSOLE
    ///   우측 창  3D 맵 · RWR · WEAPON SYSTEM
    ///   AR 층    적 마커 · 미사일 락온 · 우선순위 · 조준 X · 리드 · 시선 Y · 위협 방위 화살표
    ///            → 모니터 위 실제 방향 (뒤쪽 적도 그 방향에 표시)
    ///   전술 레이어 (LLM set_tactical_map_layer — TacticalHudLayers.cs): Threat 경보 · Radar 위협 영역 3D 껍질 · Terrain Godot식 지형
    /// </summary>
    [DefaultExecutionOrder(100)]
    public sealed partial class TacticalHud : MonoBehaviour
    {
        public enum HudLayout { Collimated, Cockpit }

        [Tooltip("Collimated = Godot와 같은 단일 시준 HUD, Cockpit = 3분할 곡면 패널 + 360° AR")]
        public HudLayout layout = HudLayout.Collimated;
        [Tooltip("Cockpit 배치에서 쓸 디스플레이 (비우면 같은 오브젝트에서 찾음)")]
        public CockpitDisplay cockpit;
        [Tooltip("콕핏 패널의 가상 높이 (Godot px) — 작을수록 글자 · 선이 커짐")]
        public float centerVirtualHeight = 420f, sideVirtualHeight = 520f;
        [Tooltip("AR: 기수에서 이 각도(°) 밖의 위협만 방위 화살표")]
        public float arBearingMinDeg = 30f;
        [Tooltip("콕핏: 표적 마커(적 · 미사일 · 락온 괄호 · 리드)를 구형 모니터 면에 직접 (끄면 AR 큐브 면)")]
        public bool sphereMarkers = true;
        [Tooltip("원근감: 마커를 표적의 실제 거리에 (VR 입체 깊이 = 표적), 이 거리(m)까지. 0이면 모두 모니터 면에")]
        public float markerMaxDepth = 200f;
        [Tooltip("콕핏: 모니터 위 중앙 HUD의 가로/세로 비 (헤딩 레일 길이) — Godot 16:9 화면과 같게")]
        public float centerHudAspect = 16f / 9f;

        /// <summary>마지막 프레임에 중앙 HUD를 모니터(AR 앞면)에 그렸는지 (테스트).</summary>
        public bool CenterDrawnOnMonitor { get; private set; }

        [Tooltip("HUD를 붙일 콕핏 리그 (앞 = 조준선)")]
        public Transform rig;
        public Camera viewCamera;
        [Tooltip("HUD 평면 거리 (m) — 멀수록 VR에서 표적과 초점이 맞음")]
        public float distance = 50f;
        public bool visible = true;
        [Tooltip("HUD 크기 배율 (하단 패널 제외) — Godot ui_scale")]
        [Range(0.3f, 1.2f)] public float uiScale = 1f;
        [Tooltip("이 FOV(°)의 화면 높이 = Godot 화면 높이")]
        public float referenceFovDeg = 80f;
        [Tooltip("Godot 픽셀 치수의 기준 화면 높이 (px)")]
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
        [Tooltip("이 거리 안의 화면 밖 적 → 위협 화살표 (m)")]
        public float threatRange = 150f;

        // ── Godot 색 ──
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
        // 조준 X자 (Godot GazeReticle.draw_x)
        const float XRadius = 46f, XBarThick = 0.095f;
        GazeReticleView gazeView;
        // 구면 마커 면 (프레임마다 빌려 씀)
        readonly List<HudSphereSlot> slots = new List<HudSphereSlot>();
        int slotsUsed;
        bool arSlotMode;
        float arOutline = 1.5f;

        /// <summary>마지막 프레임에 구면 위에 그린 마커 면 수 (테스트).</summary>
        public int SphereMarkerCount { get; private set; }
        /// <summary>구면 마커 면 i (테스트).</summary>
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

        HudSurface hud;     // 지금 그리는 면
        HudPen pen;
        HudSpace space;     // 지금 투영에 쓰는 면 (시준 평면 또는 AR 큐브 면)
        HudSpace main;      // Collimated
        HudSpace[] faces;   // Cockpit AR: 0 앞 · 1 오른쪽 · 2 뒤 · 3 왼쪽 · 4 위 · 5 아래 (CockpitDisplay 소유)
        Transform arRef;    // AR 투영 원점 = 모니터 중심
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

        float h;        // 기준 화면 높이 × uiScale (단위)
        float hs;       // 기준 화면 높이 (단위, 배율 없음 — 하단 패널)
        float halfW;    // 화면 반 폭 (단위)
        float px;       // Godot 1 px → 단위
        float time;
        float damageFlash;
        readonly List<string> logLines = new List<string>();
        string lastLog = "";
        float startTime;
        float prioritySysUntil;
        string aiOverrideShown = "";
        float aiOverrideUntil;

        // 브레인웨이브 합성 파형 (hud_wave.gd)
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
                if (layout == HudLayout.Cockpit) Debug.LogWarning("[TacticalHud] Cockpit 배치인데 CockpitDisplay가 없음 → Collimated");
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

        /// <summary>지형 위 고도 (m). 지형이 없으면 none.</summary>
        string AltText(string none)
        {
            float? agl = GroundProbe.AltitudeAgl(transform.position);
            return agl.HasValue ? $"{agl.Value:0}" : none;
        }

        /// <summary>그리기 대상 바꾸기.</summary>
        void Use(HudSurface s)
        {
            hud = s;
            pen = s.pen;
            if (s is HudSpace sp) space = sp;
        }

        /// <summary>모니터 기준 방향이 가장 많이 향한 큐브 면 (CockpitDisplay.FaceRotations 순서).</summary>
        static int FaceOf(Vector3 l)
        {
            float ax = Mathf.Abs(l.x), ay = Mathf.Abs(l.y), az = Mathf.Abs(l.z);
            if (az >= ax && az >= ay) return l.z >= 0f ? 0 : 2;
            if (ax >= ay) return l.x >= 0f ? 1 : 3;
            return l.y >= 0f ? 4 : 5;
        }

        /// <summary>AR: 그 월드 점이 있는 면을 고름 (테스트 · 디버그).</summary>
        public int ArFaceOf(Vector3 world) => FaceOf((arRef != null ? arRef : rig).InverseTransformPoint(world));

        /// <summary>AR 면 i의 캔버스 (테스트).</summary>
        public HudSurface ArFace(int i) => faces != null && i >= 0 && i < faces.Length ? faces[i] : null;

        /// <summary>시준 HUD 캔버스 (Collimated, 테스트).</summary>
        public HudSurface Main => main;

        /// <summary>마지막 프레임에 AR 면마다 그린 표적 마커 수 (테스트).</summary>
        public int[] ArMarkerCounts { get; } = new int[6];
        /// <summary>마지막 프레임 AR 위협 방위 화살표 수 (테스트).</summary>
        public int ArBearingArrows { get; private set; }

        void OnLog(string text)
        {
            if (text == lastLog) return;   // 직전과 같은 문구 무시
            lastLog = text;
            logLines.Add($"<color=#8a929c>{Time.time - startTime:000.0}</color>  {text}");
            while (logLines.Count > maxLogLines) logLines.RemoveAt(0);
        }

        // ── Godot 좌표(y 아래 +) → 캔버스 ──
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

        /// <summary>Godot text(pos) — pos = 왼쪽 기준선.</summary>
        void Txt(Vector2 g, string s, int size, Color c, TextAnchor a = TextAnchor.LowerLeft, float width = 600f, FontStyle st = FontStyle.Normal)
            => hud.Text(F(g) + new Vector2(0f, -size * 0.28f), s, size, c, a, width, st);
        /// <summary>Godot text_centered(center) — center.x 가운데, y 기준선.</summary>
        void TxtC(Vector2 g, string s, int size, Color c) => Txt(g, s, size, c, TextAnchor.LowerCenter);

        static Color A(Color c, float a) => new Color(c.r, c.g, c.b, a);
        static Color Mul(Color c, float k) => new Color(c.r, c.g, c.b, c.a * k);

        // ─────────────────────────────────────────────
        void LateUpdate()
        {
            if (hud == null) return;
            SyncLayers();   // 전술 레이어 (3D 위협 껍질 · 전술 지형) — HUD를 숨겨도 반영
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

        /// <summary>시준 평면 · AR 면 치수 (기준 FOV 화면 = Godot 화면).</summary>
        void SetArMetrics()
        {
            float k = space.metersPerUnit;
            hs = 2f * Mathf.Tan(referenceFovDeg * 0.5f * Mathf.Deg2Rad) * space.distance / k;
            h = hs * uiScale;
            px = hs / referenceScreenPx;
            float aspect = viewCamera != null ? viewCamera.aspect : 16f / 9f;
            halfW = hs * aspect * 0.5f;
        }

        /// <summary>콕핏 패널 치수: 캔버스 = RT 픽셀, 원점 가운데. Godot 1 px = 패널 높이 / 가상 높이.</summary>
        void SetPanelMetrics(HudPanelSurface s, float virtualHeight, float contentFill)
        {
            hs = s.height * contentFill;
            h = hs * uiScale;
            px = s.height / Mathf.Max(virtualHeight, 50f);
            halfW = s.width * 0.5f;
        }

        // ═════════════════════════════════════════════
        //  콕핏 배치 (CockpitDisplay: 360° 모니터 위 중앙 HUD + AR 층 + 좌 · 우 계기 창)
        // ═════════════════════════════════════════════
        void DrawCockpit()
        {
            bool windows = cockpit.HasWindows;   // 씬에 편집용 패널(CockpitPanels)이 있으면 좌 · 우 창은 안 그림
            foreach (var f in faces) f.Begin();
            if (windows)
            {
                cockpit.Left.Begin();
                cockpit.Right.Begin();
            }

            // ── 중앙 HUD: 씬에 편집용 중앙 HUD(CockpitPanels)가 있으면 그것, 없으면 모니터 정면(AR 앞면)에 실제 각도 1:1 ──
            bool sceneCenter = cockpit.ScenePanels != null && cockpit.ScenePanels.HasCenter;
            if (!sceneCenter)
            {
                Use(faces[0]);
                SetArMetrics();
                halfW = hs * centerHudAspect * 0.5f;   // 헤딩 레일 폭 (모니터엔 화면 가장자리가 없음)
                faces[0].pen.OutlineExtra = 3f * uiScale * px;
                DrawCenter();
                DrawGLoad();
                DrawMissileWarning();
            }
            CenterDrawnOnMonitor = !sceneCenter;

            // ── AR: 실제 방향 (큐브 면은 그릴 때마다 OnScreen이 고름) ──
            for (int i = 0; i < ArMarkerCounts.Length; i++) ArMarkerCounts[i] = 0;
            Use(faces[0]);
            SetArMetrics();
            // 마커 · 조준은 구형 모니터 면 위의 작은 면에 (sphereMarkers) — 큐브 면 경계에서 각지지 않게
            slotsUsed = 0;
            arSlotMode = sphereMarkers && arRef != null;
            arOutline = 1.5f * uiScale * px;
            foreach (var f in faces) f.pen.OutlineExtra = arOutline;
            DrawMarkers();
            DrawLayerMarkers();   // 전술 레이어 표식 (Threat 경보 · Radar 위치)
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
                // ── 좌측 창 ──
                Use(cockpit.Left);
                SetPanelMetrics(cockpit.Left, sideVirtualHeight, 1f);
                pen.OutlineExtra = 3f * px;
                DrawLeftPanel();

                // ── 우측 창 ──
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
        //  중앙 계기 (hud_center.gd)
        // ═════════════════════════════════════════════
        float pitchRad, rollRad, headingDeg;

        void DrawCenter()
        {
            Vector3 f = transform.forward;
            pitchRad = Mathf.Asin(Mathf.Clamp(f.y, -1f, 1f));
            rollRad = Mathf.Atan2(transform.right.y, transform.up.y);   // + = 좌측 롤 (오른 날개가 올라감)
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
            if (!IsCockpit) DrawWarningArrows();   // 콕핏: 위협 방위는 AR(DrawThreatBearingsAr)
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

            // 속도 벡터 캐럿: 테이프 위 비행 경로각(속도의 상하 각도) 위치에 안쪽을 가리키는 삼각형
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

        /// <summary>속도 벡터를 그릴 만큼 움직이는가 (vel = 월드 속도).</summary>
        bool VelocityShown(out Vector3 vel)
        {
            vel = ship != null && ship.Body != null ? ship.Body.linearVelocity : Vector3.zero;
            return vel.sqrMagnitude > VecMinSpeed * VecMinSpeed;
        }

        bool PitchLockedNow => modes != null && modes.isActiveAndEnabled && modes.PitchLocked;

        Color VecColor() => PitchLockedNow ? Warning : HudGreen;

        /// <summary>
        /// 속도 벡터 마커 (비행 경로 표시): 기체가 실제로 움직이는 방향에 원 + 날개 기호, 옆에 "VEC +xx°" (비행 경로각).
        /// 화면 밖이면 가장자리에 고정 + 화살표. Ground Skim이면 "PITCH LOCK · ASC/DESC" (피치 입력 무시, 고도는 상승 · 하강으로만).
        /// </summary>
        void DrawLookMarker()
        {
            if (!VelocityShown(out Vector3 vel)) return;
            Vector3 world = rig.position + vel.normalized * 10000f;
            Vector2 g;
            bool clamped = false;
            if (IsCockpit)
            {
                if (!OnScreen(world, out g)) return;   // 360° 모니터: 그 방향 면에
            }
            else
            {
                Vector3 l = rig.InverseTransformDirection(vel);
                if (l.z < 0.05f * vel.magnitude)
                {
                    // 뒤로 움직이는 중: 화면 가장자리에 그 방향 화살표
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

        /// <summary>고도계 왼쪽 작은 지면 방향 화살표 (씬 HUD BuildAltDownArrow와 같은 치수): c(Godot 좌표) 중심, 화살 끝이 실제 중력 방향.</summary>
        void DrawAltDownArrow(Vector2 c, float u)
        {
            float ang = HmdGauges.DownAngle(transform, out float k) * Mathf.Deg2Rad;
            if (k <= 0.01f) return;
            Color col = Mul(HmdGauges.Ground, k);
            float ca = Mathf.Cos(ang), sa = Mathf.Sin(ang);
            Vector2 P(Vector2 v) => c + F(new Vector2(v.x * ca - v.y * sa, v.x * sa + v.y * ca));   // 위 + 기준으로 돌려 Godot(아래 +)로
            float half = CockpitPanelsFactory.AltArrowHalf * u, head = CockpitPanelsFactory.AltArrowHead * u, w = LW * 1.25f;
            L(P(new Vector2(0f, half)), P(new Vector2(0f, -half)), col, w);
            L(P(new Vector2(-head, -half + head)), P(new Vector2(0f, -half)), col, w);
            L(P(new Vector2(head, -half + head)), P(new Vector2(0f, -half)), col, w);
        }

        /// <summary>
        /// HMD 지면 표시 (HmdGauges 모양 — GazeReticleView와 같음): c(Godot 좌표) 둘레 반경 ringR 기준, 실제 중력 방향으로.
        /// 굵은 주황 땅 호 + 빗금 + 이중 셰브론. 방향이 애매하면 흐려짐. widthMul = 선 굵기 배율 (HMD는 조금 가늘게).
        /// </summary>
        void DrawGround(Vector2 c, float ringR, float widthMul)
        {
            float ang = HmdGauges.DownAngle(transform, out float k) * Mathf.Deg2Rad;
            if (k <= 0.01f) return;
            Color col = Mul(HmdGauges.Ground, k), hatch = Mul(HmdGauges.GroundHatch, k);
            float ca = Mathf.Cos(ang), sa = Mathf.Sin(ang);
            Vector2 P(Vector2 v) => c + F(new Vector2(v.x * ca - v.y * sa, v.x * sa + v.y * ca));   // 위 + 기준으로 돌려 Godot(아래 +)로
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
            TxtC(new Vector2(-0.36f * u, ty), AltText("----"), fs, White);   // 고도: 지형 위 (지형 없으면 ----)
            DrawAltDownArrow(new Vector2(CockpitPanelsFactory.AltArrowX * u, ty - fs * 0.55f), u);   // 고도계 왼쪽 지면 화살표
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

        /// <summary>HMD 소형 계기 (HmdGauges 규칙): 조준선 c(Godot 좌표) · 반경 r 둘레에 좌우 잔량 바 + 지면 표시.</summary>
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

        /// <summary>SYS 문구 · 색 (씬 패널 CockpitPanels도 같은 규칙).</summary>
        public void GetSysStatus(out string sys, out Color col) => SysStatus(out sys, out col);
        /// <summary>WEAPON SYSTEM 본문 (Godot _build_weapon_text).</summary>
        public string WeaponSystemText => WeaponText();
        /// <summary>MAIN CONSOLE 상태 3줄 (Godot _build_status_text).</summary>
        public string ConsoleStatusText => StatusText();
        /// <summary>AI 상태 이름 · 색 (OFF / AUTO / ASSIST / EVADE).</summary>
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

        /// <summary>Godot player._build_crosshair_status의 SYS 문구 · 색.</summary>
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

        /// <summary>경보 화살표: 항상 노란색, 위협 방향이면 더 큰 빨간 화살표가 아래에 깔림 (깜빡임).</summary>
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
        //  표적 마커 (target_markers.gd)
        // ═════════════════════════════════════════════
        /// <summary>월드 점 → Godot 좌표 (화면 중앙 원점). 화면 안이면 true.</summary>
        /// <summary>
        /// Collimated: 화면 안이면 true. Cockpit(AR): 그 점이 있는 큐브 면으로 그리기 대상을 바꾸고 항상 true
        /// (360° — 바로 다음 그리기는 그 면에 들어감).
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
                    // 그 방향의 모니터 구면에 작은 면을 붙이고 원점 둘레에 그림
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

        /// <summary>지금 면 그대로 투영 (같은 요소의 둘째 점 — 면이 바뀌면 안 됨).</summary>
        bool OnSameSurface(Vector3 world, out Vector2 g)
        {
            if (!IsCockpit) return OnScreen(world, out g);
            if (hud is HudSphereSlot sl) return sl.Project(world, out g);
            g = Vector2.zero;
            if (!space.Project(world, out var p)) return false;
            g = new Vector2(p.x, -p.y);
            return true;
        }

        /// <summary>기수 방향 (Collimated: 화면 중앙, Cockpit: 앞 면 중앙).</summary>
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
                    if (t == gazeCand) Corners(mp, s + 10f * uiScale * px, Spotted, enemyLw * 1.4f);   // 락온 버튼을 누르면 락온될 미사일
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
                if (t == gazeCand) Corners(p, rOut + 10f * uiScale * px, Spotted, enemyLw * 1.4f);   // 클릭하면 락온될 적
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
        //  조준 X자 (aim_hex.gd + GazeReticle.draw_x)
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
                return;   // 미사일은 자동 락온 · 탐색 X자 없음
            }
            if (!targeting.LockHeld) return;
            if (targeting.IsGazeAiming) return;
            bool locked = Targetable.Valid(targeting.LockTarget);
            if (!locked)
            {
                UseFront();
                DrawX(Vector2.zero, false, 1.4f, 0.42f);   // 탐색 중: 화면 중앙(기수) 큰 X자
                return;
            }
            if (msl || !targeting.HasLead) return;
            Vector2 pip;
            if (IsCockpit)
            {
                if (!OnScreen(targeting.LeadPoint, out pip)) return;   // 리드 점이 있는 면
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
        //  시선 레티클 (gaze_reticle.gd — Y자, 락온 시 대상에 붙음)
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
            // 콕핏: 구형 모니터 위에 GazeReticleView가 직접 띄움 (AR 큐브 면 경계에서 각져 보이지 않게)
            if (IsCockpit && (gazeView != null || (gazeView = GetComponent<GazeReticleView>()) != null)) return;
            Vector2 c;
            if (IsCockpit)
            {
                if (!OnScreen(arRef.position + g.AimDirection * 10000f, out c)) return;   // 시선 방향의 면 (360°)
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
                pen.Dot(gp, 2.5f * k, XTickLocked);   // 서클이 적에 붙은 동안 실제 시선 위치
        }

        /// <summary>공용 Y자 레티클: 둥근 막대 3개(좌상 · 우상 · 아래, 120°) + 중앙 방사 눈금 6개.</summary>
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
        //  우상단 원형 3D 맵 (hud_map.gd)
        // ═════════════════════════════════════════════
        void DrawMap()
        {
            float d = 240f * uiScale * px, margin = 24f * uiScale * px;
            DrawMap(new Vector2(halfW - margin - d * 0.5f, -hs * 0.5f + margin + d * 0.5f), d);
        }

        /// <summary>원형 3D 맵 — 중심 c, 지름 d (Godot 좌표).</summary>
        void DrawMap(Vector2 c, float d)
        {
            if (targeting == null) return;
            float R = d * 0.5f * 0.8f, tilt = 0.45f, range = targeting.irstRange;
            Color grid = new Color(0.92f, 0.95f, 1f, 0.3f), player = new Color(0.45f, 1f, 0.6f, 1f),
                contact = new Color(1f, 0.35f, 0.25f, 1f), lockedC = new Color(1f, 0.85f, 0.2f, 1f);
            // 원형 패널 배경 + 테두리 (외곽선 → 코어)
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
                var b = c + new Vector2(l.x * R, -l.z * R * tilt);   // 전방은 위쪽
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
        //  하단 패널 (hud.tscn Bottom: BRAINWAVE · MAIN CONSOLE · WEAPON SYSTEM) — ui_scale 영향 없음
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

        /// <summary>패널 = 반투명 둥근 배경 + 2패스 테두리 (hud.gd _setup_panel).</summary>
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

        // ── 브레인웨이브 파형 (hud_wave.gd) ──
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
        //  콕핏 좌 · 우 패널, 터널비전 게이지, AR 위협 방위 (콕핏 배치에서 새로 생긴 요소)
        // ═════════════════════════════════════════════
        void CountAr(Vector3 world)
        {
            if (IsCockpit) ArMarkerCounts[FaceOf(arRef.InverseTransformPoint(world))]++;
        }

        /// <summary>세로로 쌓은 칸 (weights 비율로 top..bottom을 나눔).</summary>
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

        /// <summary>좌측: BRAINWAVE · EEG 4CH · AI 개입 권한 · 추력 · MAIN CONSOLE.</summary>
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

        /// <summary>우측: 3D 맵 · RWR · WEAPON SYSTEM.</summary>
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

        /// <summary>EEG 4채널 상태 (UDP 5007 passive BCI: panic · relax · load · soft readiness).</summary>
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

        /// <summary>AI 개입 권한 (TacticalAssistBridge 실효 권한 · 상한) + 개입 레이어 L1~L4.</summary>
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
            L(new Vector2(cx, y1 - 8f * px), new Vector2(cx, y1 + 8f * px), Warning, 1.5f * px);   // 상한 눈금
            Txt(new Vector2(r.xMax - m, y1 + small * 0.35f), aiOn ? $"{auth * 100f:0}%" : "OFF", small, HudPrimary, TextAnchor.LowerRight, 120f * px);

            // L1 ~ L4 램프: 테두리 = 레이어 켜짐, 채움 = 지금 근거 있음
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

        /// <summary>추력 (FBW 힘 / 최대) · 속도 (/ 실효 제한) · 부스트.</summary>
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

        /// <summary>RWR — 나를 노리는 미사일(MANPADS = "IR") · 나를 탐지한(교전 중) 적 · 대공포 레이더("AAA") · IRST 접촉의 방위 (위 = 기수, 안쪽일수록 가까움).</summary>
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
                if (mine && !RwrSymbols.MissileShown(t.Missile, rwrThreats)) continue;   // MANPADS: IRST가 화염을 잡기 전엔 무경보
                bool engaged = false, aaa = false, aaaLock = false;
                if (!t.IsMissile)
                {
                    if (RwrSymbols.IsPassive(t)) continue;                              // MANPADS 사수: 패시브
                    if (RwrSymbols.TryAaa(t, transform.position, rwrSelf, out bool aaaShow, out aaaLock))
                    {
                        if (!aaaShow) continue;                                         // 광학 모드 · 거리 밖: 침묵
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

        /// <summary>G 표시 (중앙 패널 아래쪽).</summary>
        void DrawGLoad()
        {
            if (cockpit == null) return;
            float g = cockpit.GLoad;
            float y = 0.40f * h, x1 = 0.13f * h;
            int fs = Fs(10f);
            Txt(new Vector2(x1 + 6f * px, y + fs * 0.35f), $"G {g:0.0}", fs, g >= cockpit.gOnset ? Warning : DimC, TextAnchor.LowerLeft, 200f * px);
        }

        /// <summary>
        /// AR 위협 방위: 기수 주위 링에 Godot 경보 화살표 4개(노랑) + 기수에서 arBearingMinDeg 밖 위협마다
        /// 실제 방위(머리 위 · 뒤 포함)를 가리키는 화살표 (미사일 = 빨강 깜빡임).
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
                dir = dir.sqrMagnitude < 1e-4f ? new Vector2(0, 1) : dir.normalized;   // 바로 뒤 → 아래
                Vector2 c = dir * warningArrowDistH * h * 1.15f;
                Color col = mine ? Mul(Threat, pulse) : Warning;
                Chevron(c, dir, 0.011f * h * 1.6f, 0.008f * h * 1.6f, col, LW + (mine ? 2f : 1f) * px);
                string lab = (mine ? "MSL " : "") + $"{l.magnitude:0}m" + (l.z < 0f ? " 6" : "");   // 6 = 뒤쪽 (6시)
                TxtC(c + dir * 0.02f * h + new Vector2(0, Fs(10f) * 0.35f), lab, Fs(10f), col);
                ArBearingArrows++;
            }
        }

        // ═════════════════════════════════════════════
        //  경보 · 피격 (hud.gd)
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
