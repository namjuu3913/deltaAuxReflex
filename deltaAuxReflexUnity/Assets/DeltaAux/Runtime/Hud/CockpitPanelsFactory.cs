using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace DeltaAux.Hud
{
    /// <summary>
    /// 콕핏 UI를 씬 오브젝트로 만든다 (에디터 메뉴 Tools > Create VR HUD + Lap Console · 씬 빌더 · 테스트 공용).
    /// 결과는 평범한 씬 오브젝트라 Scene 뷰에서 마우스로 옮기고 고칠 수 있다:
    ///   · PanoramicMonitor — 반경 3.5 m 360° 모니터 (에디터에서도 보임, 모양은 재질에서)
    ///   · VR HUD Panels    — UI 루트 (원점 = 조종사 눈), 값 연결은 CockpitPanels
    ///       Center HUD    모니터 정면 0°, 0° — Godot 중앙 HUD를 같은 크기로: 캔버스 1920 × 1080 단위, 1 단위 = Godot 1 px
    ///                     (MonitorUiCanvas + MonitorUI 셰이더로 구면에 붙임. 피치 테이프 · 헤딩 레일은 모니터 셰이더가 그림)
    ///       Lap Console   무릎 위 6분할 곡면 콘솔 (LapConsole이 원호 배치 — 평면 월드 캔버스, 기본 UI 셰이더)
    ///         OuterLeft  Brainwave    1.6:1  EEG 4CH · 링크 · 뇌파 상태
    ///         InnerLeft  AiFbw        1:1    LAYA OVERRIDE · FBW 모드 · 보조 레이어 L1~L3
    ///         Center     MainConsole  2:3    THRUST · STATUS · 조작형 페이지(탭) — LapConsoleScreen, GraphicRaycaster
    ///         BottomCenter HoloMap    구     4 km 3D 구형 홀로그램 맵 + RWR (파란 가산 발광) — HoloTacticalMap
    ///         InnerRight Map          1:1    전체 지형 지도 (북쪽 위, 실행 때 Terrain으로 구움 — CockpitPanels) · 지형 없으면 레이더
    ///         OuterRight Weapons      1.6:1  WEAPON SYSTEM
    /// 360° 표적 마커(AR)는 실행 중에 모니터에 그려진다.
    /// </summary>
    public static class CockpitPanelsFactory
    {
        public const string RootName = "VR HUD Panels";
        public const string LapRootName = "Lap Console";
        public const string MonitorName = "PanoramicMonitor";
        public const float MonitorRadius = 3.5f, UiRadius = 3.4f;
        /// <summary>모니터 위 추가 캔버스 (Tools > Add Monitor UI Canvas): 가로 각도(°) · 캔버스 폭(단위).</summary>
        public const float PanelDeg = 16f, CanvasWidth = 1000f;
        /// <summary>모니터 위 캔버스 배율 (m/단위) — 구면 호 길이 기준.</summary>
        public static float PanelScale => UiRadius * PanelDeg * Mathf.Deg2Rad / CanvasWidth;
        /// <summary>중앙 HUD: Godot 화면 1920 × 1080 px, 세로 80°.</summary>
        public const float CenterW = 1920f, CenterH = 1080f, CenterFovDeg = 80f;
        /// <summary>Godot hud_center: 피치 테이프 0.0085h/°, 헤딩 레일 0.0115h/°.</summary>
        public const float PitchUnitsPerDeg = 0.0085f * CenterH, HeadingUnitsPerDeg = 0.0115f * CenterH;

        /// <summary>랩 콘솔 캔버스 크기 (단위 · LapConsole.PanelScale m/단위, 기본 0.2 mm): 바깥 1.6:1 · 안쪽 1:1 · 중앙 2:3 · 원 지름.</summary>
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
        /// rig 아래에 모니터(없으면) · 중앙 HUD · 랩 콘솔을 만들고 CockpitPanels에 요소를 연결해 돌려준다.
        /// monitorMaterial: 모니터 재질. uiMaterial: 중앙 HUD 구면 UI 재질 · holoMaterial: 3D 홀로그램 재질 (비우면 임시).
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

        /// <summary>360° 모니터 씬 오브젝트.</summary>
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
        /// 모니터 위 빈 UI 캔버스 하나 (Tools > Add Monitor UI Canvas). size = 캔버스 단위, scale = m/단위.
        /// background면 반투명 바탕 + 테두리.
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
            go.GetComponent<CanvasScaler>().dynamicPixelsPerUnit = 4f;   // 글자 선명도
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
        //  공용 조각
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

        /// <summary>a → b 선분 (두께 w).</summary>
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

        /// <summary>가로 게이지: 배경 트랙 + "Fill" (anchorMax.x = 값).</summary>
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

        /// <summary>세로 게이지: 배경 트랙 + "Fill" (아래에서 위로, anchorMax.y = 값).</summary>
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

        /// <summary>영역 안 좌표: 왼쪽에서 x, 위에서 y → 영역 중심 기준.</summary>
        static Vector2 In(RectTransform sec, float x, float y) => new Vector2(-sec.sizeDelta.x * 0.5f + x, sec.sizeDelta.y * 0.5f - y);

        /// <summary>십자선 단위 u (중앙 HUD 캔버스 단위) — BuildCenter와 같은 식.</summary>
        public static float CrosshairUnit => 0.215f * CenterH * 0.6f * 0.4f / 0.3f;

        /// <summary>Tools > Restore Center HUD Gauges가 십자선에서 지우고 세로 게이지를 새로 만드는 이름 (잠깐 있던 수평 잔량 바 포함 — 이제 HMD로).</summary>
        public static readonly string[] CenterWeaponGaugeNames = { "GunHeat", "RifleAmmo", "GunBar", "RifleBar", "GunLabel", "RifleLabel" };
        /// <summary>없어진 중앙 HUD 요소 (터널비전 게이지) — Tools > Update Center HUD가 옛 씬에서 지움.</summary>
        public static readonly string[] RemovedCenterNames = { "TunnelLabel", "Tunnel" };
        /// <summary>없어진 무기의 십자선 게이지 (레이저 3발) — 같은 메뉴가 옛 씬에서 지움.</summary>
        public static readonly string[] RemovedCrosshairNames = { "Laser1", "Laser2", "Laser3" };
        /// <summary>옛 롤 링 바깥 지면 표시 이름 (Tools > Update Center HUD가 옛 씬에서 지움 — 이제 고도계 옆 화살표).</summary>
        public const string DownMarkerName = "DownMarker";
        /// <summary>고도계 왼쪽 지면 방향 화살표 이름 (십자선 아래, Tools > Update Center HUD가 지우고 새로 만듦).</summary>
        public const string AltDownArrowName = "AltDownArrow";
        /// <summary>롤 링 반지름 (중앙 HUD 캔버스 단위) — BuildCenter와 같은 식.</summary>
        public static float RollRingRadius => 0.215f * CenterH * 0.6f;

        // 고도계 옆 화살표 치수 (십자선 단위 u 배수 — TacticalHud 런타임 HUD와 같음)
        public const float AltArrowX = -0.52f, AltArrowHalf = 0.04f, AltArrowHead = 0.028f;

        /// <summary>
        /// 고도계 왼쪽 작은 지면 방향 화살표 (주황, HmdGauges.Ground): 화살 끝이 실제 중력 방향 (뒤집히면 위로).
        /// CockpitPanels가 매 프레임 돌림 — 방향이 애매하면(기수 수직) 흐려짐. HMD 지면 표시는 따로 (GazeReticleView).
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

        /// <summary>십자선 아래 발칸 열(왼쪽) · 라이플 잔탄(오른쪽) 세로 게이지 (원래 중앙 HUD).</summary>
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
        //  중앙 HUD (Godot hud_center.gd와 같은 치수 — 1 단위 = Godot 1 px, 화면 높이 1080)
        // ─────────────────────────────────────────────
        static void BuildCenter(RectTransform cv, CockpitPanels p)
        {
            const float h = CenterH;
            float ringR = 0.215f * h * 0.6f;      // ringRadius × ringScale
            float u = ringR * 0.4f / 0.3f;        // crosshairScale
            const float lw = 2f;

            // 피치 테이프 2줄 · 헤딩 레일 1줄은 모니터 셰이더가 기존 스타일로 그린다 (월드 수평 고정 — PanoramicMonitor.mat의 Angle Gauges)
            p.pitchTapes = new RectTransform[0];
            p.headingStrips = new RectTransform[0];

            // 롤 링 (롤만큼 회전, 초록 = 수평)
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

            // 계기 통합 십자선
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

            // 미사일 6칸 (가로선 아래, 좌 3 · 우 3)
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

            // SYS · 상단 육각 (뼈대) · 미사일 경보 · 터널비전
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
            float ty = -sysY - 30f, tx = 0.13f * h;   // SYS 바로 아래 (계기판 줄 위)
            p.gText = Label("GLoad", cv, new Vector2(tx + 6f + 50f, ty), "G 0.0", 10, DimC, TextAnchor.MiddleLeft, 100f);
        }

        // ═════════════════════════════════════════════
        //  랩 콘솔 (무릎 위 6분할) — 캔버스 좌표: 원점 = 패널 중심, In(rt, x, y) = 왼쪽 위 기준
        // ═════════════════════════════════════════════

        /// <summary>
        /// CockpitPanels 루트 아래에 랩 콘솔(6 패널 + LapConsole 배치)을 만들고 값 연결 필드를 채운다.
        /// Tools > Rebuild Lap Console도 이것을 쓴다 (중앙 HUD는 그대로).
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

        /// <summary>랩 콘솔 슬롯의 캔버스들 (OuterLeft → OuterRight — 홀로그램 슬롯은 캔버스 아님).</summary>
        public static Canvas[] LapCanvases(LapConsole lap)
        {
            var list = new List<Canvas>();
            foreach (var s in lap.Slots)
                if (s != null && s.TryGetComponent<Canvas>(out var c)) list.Add(c);
            return list.ToArray();
        }

        /// <summary>둥근 반투명 다크 패널 캔버스 (평면 월드 캔버스 + 바탕 + 테두리). interactive면 GraphicRaycaster.</summary>
        static RectTransform LapCanvas(Transform parent, string name, Vector2 size, bool circleShape, bool interactive = false)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler));
            go.layer = parent.gameObject.layer;
            var rt = (RectTransform)go.transform;
            rt.SetParent(parent, false);
            rt.sizeDelta = size;
            go.GetComponent<Canvas>().renderMode = RenderMode.WorldSpace;
            go.GetComponent<CanvasScaler>().dynamicPixelsPerUnit = 3f;   // 글자 선명도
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

        /// <summary>왼쪽 끝 x · 세로 중심 y (위에서) 기준 글자.</summary>
        static Text LeftLabel(string name, RectTransform rt, float x, float y, string text, int size, Color col, float width)
            => Label(name, rt, In(rt, x + width * 0.5f, y), text, size, col, TextAnchor.MiddleLeft, width);

        /// <summary>오른쪽 끝 x 기준 글자.</summary>
        static Text RightLabel(string name, RectTransform rt, float right, float y, string text, int size, Color col, float width)
            => Label(name, rt, In(rt, right - width * 0.5f, y), text, size, col, TextAnchor.MiddleRight, width);

        /// <summary>패널 제목 + 구분선.</summary>
        static Text PanelTitle(RectTransform rt, string title, float y = 42f)
        {
            float w = rt.sizeDelta.x;
            Box("TitleDivider", rt, In(rt, w * 0.5f, y + 32f), new Vector2(w - 48f, 2f), Divider);
            return LeftLabel("Title", rt, 30f, y, title, 28, White, w - 60f);
        }

        static void HDivider(RectTransform rt, float y) => Box("Divider", rt, In(rt, rt.sizeDelta.x * 0.5f, y), new Vector2(rt.sizeDelta.x - 48f, 2f), Divider);

        /// <summary>왼쪽 위 (x, top) · 크기 w × h의 여러 줄 본문.</summary>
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

        /// <summary>둥근 표시등 + 이름.</summary>
        static Image Lamp(string name, RectTransform rt, float cx, float cy, Vector2 size, string text, int fontSize)
        {
            var lamp = Rounded(Box(name, rt, In(rt, cx, cy), size, Track), RoundedPanel.Shape.RoundedRect, false, 12f);
            Label("Name", lamp.transform, Vector2.zero, text, fontSize, White);
            return lamp;
        }

        // ── 1. OuterLeft: 뇌파 상태 (EEG 4CH · 링크 · BCI 상태) ──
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

        // ── 2. InnerLeft: AI 상태 · 플라이 바이 와이어 ──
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

        // ── 3. Center: 메인 콘솔 (THRUST · STATUS · 조작형 페이지) ──
        /// <summary>메인 콘솔 페이지 이름 (자리만 — 내용은 ILapConsolePage 구현으로).</summary>
        public static readonly string[] ConsolePages = { "SYS", "NAV", "COMM", "CFG" };

        static RectTransform BuildMainConsole(Transform parent, CockpitPanels p)
        {
            var cv = LapCanvas(parent, "Center MainConsole", MainSize, false, interactive: true);
            float w = MainSize.x, r = w - 30f;
            PanelTitle(cv, "MAIN CONSOLE");

            // 상단: 추력 · 속도 · 부스트
            LeftLabel("ThrLabel", cv, 30f, 112f, "THR", 24, White, 90f);
            p.thrustFill = GaugeH("ThrBar", cv, In(cv, 130f + 235f, 112f), new Vector2(470f, 16f), White);
            p.thrustValue = RightLabel("ThrValue", cv, r, 112f, "0%", 24, White, 130f);
            LeftLabel("SpdLabel", cv, 30f, 165f, "SPD", 24, White, 90f);
            p.speedFill = GaugeH("SpdBar", cv, In(cv, 130f + 235f, 165f), new Vector2(470f, 16f), Focus);
            p.speedValue = RightLabel("SpdValue", cv, r, 165f, "0/0", 24, White, 130f);
            p.boostText = LeftLabel("Boost", cv, 30f, 215f, "BOOST 2.0s", 24, White, w - 60f);
            HDivider(cv, 255f);

            // 기체 상태
            LeftLabel("StatusTitle", cv, 30f, 290f, "STATUS", 26, White, 300f);
            p.consoleStatusText = BodyAt(cv, 30f, 318f, w - 60f, 175f, 23);
            HDivider(cv, 505f);

            // 하단: 조작형 디스플레이 (탭 + 페이지) — 터치 · 레이 입력 확장 자리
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

        // ── 4. BottomCenter: 4 km 3D 구형 홀로그램 맵 + RWR ──
        /// <summary>
        /// 캔버스 대신 3D 홀로그램 슬롯 (RectTransform 크기 = 구 지름 → LapConsole 배치). 지오메트리는 HoloTacticalMap이 켜질 때 만듦.
        /// 예전 평면 RWR(rwrArea)은 쓰지 않음 — RWR은 구 표면 마커로.
        /// </summary>
        static RectTransform BuildHoloMap(Transform parent, CockpitPanels p, Material holoMaterial)
        {
            var go = new GameObject("BottomCenter HoloMap", typeof(RectTransform));
            go.layer = parent.gameObject.layer;
            go.SetActive(false);   // 재질을 넣은 뒤 켜서 한 번만 만들게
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

        // ── 5. InnerRight: 맵 + 기체 레이더 (위에서 본 평면) ──
        static RectTransform BuildRadar(Transform parent, CockpitPanels p)
        {
            var cv = LapCanvas(parent, "InnerRight Radar", InnerSize, false);
            float w = InnerSize.x;
            p.radarLabel = PanelTitle(cv, "MAP");

            // 지도 자리: 실행 때 CockpitPanels가 씬 Terrain 전체를 구워 MapTexture에 넣고 아래 스코프를 숨김 (지형 없으면 스코프 = 레이더)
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

            // 레이더 스코프 (위 = 기수)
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

        // ── 6. OuterRight: 무기 시스템 ──
        static RectTransform BuildWeapons(Transform parent, CockpitPanels p)
        {
            var cv = LapCanvas(parent, "OuterRight Weapons", OuterSize, false);
            PanelTitle(cv, "WEAPON SYSTEM");
            p.weaponSystemText = BodyAt(cv, 30f, 95f, OuterSize.x - 60f, OuterSize.y - 120f, 26);
            return cv;
        }
    }
}
