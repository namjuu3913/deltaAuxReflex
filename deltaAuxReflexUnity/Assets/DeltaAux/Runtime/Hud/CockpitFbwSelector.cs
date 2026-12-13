using System;
using DeltaAux.Flight;
using DeltaAux.Input;
using UnityEngine;
using UnityEngine.UI;

namespace DeltaAux.Hud
{
    /// <summary>
    /// 수동 FBW 조정 — 왼손 조이스틱 위 수직 선택 메뉴 (World-Space). 예전 원형 메뉴를 대체 (같은 토글 버튼 · 햇).
    ///   왼쪽 열 MODE     CRUISE → NORMAL → EXTREME → BAREBONE   (위 = 안전 · 고보조, 아래 = 수동 · 고위험)
    ///   오른쪽 열 AI LAYER L3 LLM+NIL → L2 LLM → L1 NONE        (BAREBONE이면 AI OFF로 비활성)
    ///   아래 상태줄      지금 적용 중인 모드 · 레이어 · GROUND SKIM(AGL) · PANIC 자동 회피
    /// 토글 버튼(왼손 버튼 3 / Tab) 한 번 = 열기 · 닫기, 햇(방향키)으로 선택 — 규칙은 FbwSelectorLogic.
    /// 비행 축은 전혀 막지 않음. 열려 있는 동안 왼손 햇의 다른 동작(속도 ± · 채프 · 플레어)만 쉼 (HosasBindings.RadialMenuOpen).
    ///
    /// 위치: 움직이는 그립이 아니라 왼손 베이스(고정 앵커) 위 → 스틱을 기울여도 흔들리지 않음. 조종사 눈 쪽을 부드럽게 바라봄.
    /// VR이 아닐 때(데스크톱 테스트)는 시야 왼쪽 아래에 띄움 (desktopFallbackInView).
    /// UI는 코드로 만들고, 열고 닫을 때 0.15 s 스케일 · 알파 애니메이션.
    /// (씬 호환: 예전 CockpitRadialMenu 스크립트 GUID를 그대로 씀 — 저장된 씬의 컴포넌트가 이 메뉴로 바뀜.)
    /// </summary>
    [DefaultExecutionOrder(96)]
    public sealed class CockpitFbwSelector : MonoBehaviour
    {
        public PilotInput input;
        public FbwModeController modes;
        public VirtualJoystickAnimator sticks;
        [Tooltip("조종사 카메라 (비우면 CockpitDisplay.viewCamera / Camera.main)")]
        public Camera viewCamera;

        [Header("Placement")]
        [Tooltip("왼손 베이스 위 높이 (m, 리그 위쪽)")]
        public float heightAboveBase = 0.16f;
        [Tooltip("메뉴 높이 (m)")]
        public float size = 0.2f;
        [Tooltip("눈 쪽을 바라보는 회전 보간 (1/s)")]
        public float faceSmooth = 8f;
        [Tooltip("VR 헤드셋이 없으면 카메라 시야 안(왼쪽 아래)에 띄움 — 키보드로 테스트할 때")]
        public bool desktopFallbackInView = true;
        [Tooltip("데스크톱일 때 카메라 기준 위치 (m)")]
        public Vector3 desktopViewOffset = new Vector3(-0.2f, -0.1f, 0.55f);

        [Header("Input")]
        [Tooltip("햇 ▲▼ 길게 누를 때 반복 간격 (s)")]
        public float repeatInterval = 0.22f;
        [Header("Animation")]
        public float fadeTime = 0.15f;

        public FbwSelectorLogic Logic { get; } = new FbwSelectorLogic();
        public bool IsOpen => Logic.IsOpen;
        /// <summary>메뉴가 모드 · 레이어를 적용함.</summary>
        public event Action<SelectorResult> Applied;

        // 캔버스 (픽셀) — 세로로 긴 패널
        const float W = 560f, H = 600f;
        const float RowH = 86f, RowGap = 10f, ColW = 250f, TopY = 200f;
        static readonly Color Accent = new Color(0.36f, 0.85f, 0.95f);
        static readonly Color Dim = new Color(0.55f, 0.62f, 0.68f);
        static readonly Color RowBg = new Color(0.08f, 0.11f, 0.14f, 0.92f);
        static readonly Color ActiveDot = new Color(1f, 0.78f, 0.3f);
        static readonly Color Skim = new Color(1f, 0.72f, 0.25f);
        static readonly Color PanicC = new Color(1f, 0.32f, 0.25f);
        /// <summary>위계 색 (위 = 안전 청록 → 아래 = 고위험 적색).</summary>
        static readonly Color[] ModeRisk =
        {
            new Color(0.36f, 0.85f, 0.95f), new Color(0.45f, 0.95f, 0.6f), new Color(1f, 0.75f, 0.3f), new Color(1f, 0.35f, 0.3f),
        };
        static readonly Color[] LayerRisk = { new Color(0.36f, 0.85f, 0.95f), new Color(0.5f, 0.75f, 1f), new Color(0.7f, 0.72f, 0.76f) };
        static readonly string[] ModeNames = { "CRUISE", "NORMAL", "EXTREME", "BAREBONE" };
        static readonly string[] ModeSubs = { "FIGHTER  ·  300", "LOOK-MOVE  ·  300", "6DOF  ·  300", "NO AI · NO G  ·  360" };
        static readonly string[] LayerSubs = { "TACTICAL EVADE + PRIORITY", "PRIORITY · PANIC EVADE", "MANUAL · PANIC EVADE" };

        Transform root;
        CanvasGroup group;
        Text status, badges, hint, layerOff, modeHeader, layerHeader;
        Row[] modeRows, layerRows;
        float shown;   // 0..1 애니메이션
        Font font;
        bool wasPlaced;

        sealed class Row
        {
            public RectTransform rt;
            public Image bg, edge, bar, dot;
            public Text label, sub;
            public float scale = 1f;
        }

        void Start()
        {
            if (input == null) input = GetComponentInParent<PilotInput>() ?? FindFirstObjectByType<PilotInput>();
            if (modes == null) modes = GetComponentInParent<FbwModeController>() ?? FindFirstObjectByType<FbwModeController>();
            if (sticks == null) sticks = GetComponentInParent<VirtualJoystickAnimator>() ?? FindFirstObjectByType<VirtualJoystickAnimator>();
            Build();
            root.gameObject.SetActive(false);
        }

        void OnDisable()
        {
            HosasBindings.RadialMenuOpen = false;
        }

        void Update()
        {
            Logic.repeatInterval = repeatInterval;
            // 바인딩 메뉴(F1)가 열려 있으면 쉼
            if (input != null && input.Suspended)
            {
                if (Logic.IsOpen) Logic.Close();
            }
            else
            {
                bool toggle = HosasBindings.Pressed(KeyBindings.RadialMenuToggle) || KeyBindings.Pressed(KeyBindings.RadialMenuToggle);
                if (toggle)
                {
                    if (Logic.IsOpen) Logic.Close();
                    else Logic.Open(modes != null ? modes.Mode : FlightMode.Normal, modes != null ? modes.BaseLayer : AssistLayer.L3_ActiveAI);
                }
                else if (Logic.IsOpen)
                {
                    var r = Logic.Step(ReadHat(), Time.unscaledDeltaTime);
                    if (r.Applies) Apply(r);
                }
            }
            HosasBindings.RadialMenuOpen = Logic.IsOpen;
            Animate();
        }

        /// <summary>결과 적용 (모드 → 레이어 순, 둘 다 FbwModeController가 보간).</summary>
        public void Apply(SelectorResult r)
        {
            if (modes != null)
            {
                if (r.mode.HasValue) modes.SetFlightMode(r.mode.Value);
                if (r.layer.HasValue) modes.SetAssistLayer(r.layer.Value);
            }
            Applied?.Invoke(r);
        }

        static Vector2 ReadHat()
        {
            Vector2 h = HosasBindings.ReadHat();
            h.x += (KeyBindings.Held(KeyBindings.RadialHatRight) ? 1f : 0f) - (KeyBindings.Held(KeyBindings.RadialHatLeft) ? 1f : 0f);
            h.y += (KeyBindings.Held(KeyBindings.RadialHatUp) ? 1f : 0f) - (KeyBindings.Held(KeyBindings.RadialHatDown) ? 1f : 0f);
            return h;
        }

        // ─────────────────────────────────────────────
        //  상태 글 (테스트 · 다른 HUD도 씀)
        // ─────────────────────────────────────────────

        /// <summary>"NORMAL · L3 LLM+NIL" / "BAREBONE · AI OFF" (+ 보간 중이면 %).</summary>
        public static string ActiveSummary(FbwModeController m)
        {
            if (m == null) return "NO MODE CONTROLLER";
            string layer = m.AiSystemsEnabled ? m.EffectiveLayer.Label() : "AI OFF";
            return $"{m.Mode.ToString().ToUpperInvariant()}  ·  {layer}";
        }

        /// <summary>"GROUND SKIM ON  AGL 18 m" / "GROUND SKIM OFF" / "GROUND SKIM N/A (CRUISE)".</summary>
        public static string SkimSummary(FbwModeController m)
        {
            if (m == null) return "";
            if (!m.SkimAllowedInMode) return "GROUND SKIM N/A (CRUISE)";
            string agl = float.IsInfinity(m.GroundAltitude) ? "--" : $"{m.GroundAltitude:0}";
            return m.GroundSkimActive ? $"GROUND SKIM ON  AGL {agl} m" : $"GROUND SKIM OFF  AGL {agl} m";
        }

        // ─────────────────────────────────────────────
        //  표시
        // ─────────────────────────────────────────────
        void Animate()
        {
            float dt = Time.unscaledDeltaTime;
            float target = Logic.IsOpen ? 1f : 0f;
            shown = Mathf.MoveTowards(shown, target, dt / Mathf.Max(fadeTime, 0.01f));
            bool visible = shown > 0.001f;
            if (root.gameObject.activeSelf != visible) root.gameObject.SetActive(visible);
            if (!visible) return;
            float e = Mathf.SmoothStep(0f, 1f, shown);
            group.alpha = e;
            root.localScale = Vector3.one * (size / H) * Mathf.Lerp(0.85f, 1f, e);
            Place(dt);
            Draw(dt);
        }

        void Place(float dt)
        {
            var cam = viewCamera != null ? viewCamera : FindCamera();
            if (cam == null) return;
            Vector3 pos;
            Quaternion want;
            if (desktopFallbackInView && !UnityEngine.XR.XRSettings.isDeviceActive)
            {
                pos = cam.transform.TransformPoint(desktopViewOffset);
                want = Quaternion.LookRotation(pos - cam.transform.position, cam.transform.up);
            }
            else
            {
                var anchor = sticks != null ? sticks.LeftAnchor : null;
                Transform rig = anchor != null ? anchor.parent : cam.transform.parent;
                Vector3 up = rig != null ? rig.up : Vector3.up;
                pos = anchor != null ? anchor.position + up * heightAboveBase : cam.transform.TransformPoint(desktopViewOffset);
                want = Quaternion.LookRotation(pos - cam.transform.position, up);   // 앞면이 눈을 향함
            }
            root.position = pos;
            root.rotation = shown < 1f && !wasPlaced ? want : Quaternion.Slerp(root.rotation, want, 1f - Mathf.Exp(-faceSmooth * dt));
            wasPlaced = Logic.IsOpen;
        }

        Camera FindCamera()
        {
            var cd = GetComponentInParent<CockpitDisplay>() ?? FindFirstObjectByType<CockpitDisplay>();
            if (cd != null && cd.viewCamera != null) return viewCamera = cd.viewCamera;
            return Camera.main;
        }

        void Draw(float dt)
        {
            float k = 1f - Mathf.Exp(-18f * dt);
            bool open = Logic.IsOpen;
            bool inLayer = Logic.Column == SelectorColumn.Layer;
            FlightMode liveMode = modes != null ? modes.Mode : Logic.ActiveMode;
            AssistLayer baseLayer = modes != null ? modes.BaseLayer : Logic.ActiveLayer;
            bool aiOn = modes == null || modes.AiSystemsEnabled;

            // 모드 열
            for (int i = 0; i < modeRows.Length; i++)
            {
                var m = FbwSelectorLogic.Modes[i];
                bool focus = open && !inLayer && Logic.Focus == i;
                bool chosen = inLayer && Logic.PendingMode == m;
                bool active = m == liveMode;
                Paint(modeRows[i], focus, chosen, active, true, ModeRisk[i], k);
                modeRows[i].sub.text = active && modes != null && modes.GroundSkimActive && modes.SkimAllowedInMode
                    ? $"{ModeSubs[i]}  ·  <color=#ffb840>SKIM</color>" : ModeSubs[i];
            }

            // 레이어 열 — 미리보는 모드가 Barebone이면 AI OFF로 비활성
            bool layersEnabled = FbwSelectorLogic.HasLayers(Logic.PreviewMode);
            for (int i = 0; i < layerRows.Length; i++)
            {
                var l = FbwSelectorLogic.Layers[i];
                bool focus = inLayer && Logic.Focus == i;
                bool active = aiOn && l == (modes != null ? modes.EffectiveLayer : baseLayer);
                bool standby = !aiOn && l == baseLayer;   // Barebone 동안 기억 중인 레이어
                Paint(layerRows[i], focus, false, active || standby, layersEnabled, LayerRisk[i], k);
                layerRows[i].dot.color = standby ? new Color(ActiveDot.r, ActiveDot.g, ActiveDot.b, 0.35f) : ActiveDot;
                string sub = LayerSubs[i];
                if (active && modes != null && modes.PanicEvasionActive && l != AssistLayer.L3_ActiveAI)
                    sub = "<color=#ff5040>PANIC → OPENDECIDER EVADE</color>";
                else if (standby) sub = "STANDBY (BAREBONE)";
                layerRows[i].sub.text = sub;
            }
            layerOff.enabled = !layersEnabled;
            layerHeader.color = layersEnabled ? Dim : new Color(Dim.r, Dim.g, Dim.b, 0.4f);
            modeHeader.color = !inLayer ? Accent : Dim;
            if (layersEnabled) layerHeader.color = inLayer ? Accent : Dim;

            // 상태줄
            status.text = "ACTIVE  " + ActiveSummary(modes);
            string skim = SkimSummary(modes);
            bool skimOn = modes != null && modes.GroundSkimActive;
            string sk = skim == "" ? "" : skimOn ? $"<color=#ffb840>{skim}</color>" : $"<color=#8a929c>{skim}</color>";
            string pn = modes != null && modes.PanicEvasionActive ? $"   <color=#ff5040>PANIC EVADE {modes.PanicEvasionTimeLeft:0.0}s</color>" : "";
            badges.text = sk + pn;
            hint.text = inLayer ? "▲▼ LAYER   |   ▶ APPLY   |   ◀ BACK"
                : FbwSelectorLogic.HasLayers(Logic.PreviewMode) ? "▲▼ MODE   |   ▶ LAYER   |   ◀ CLOSE"
                : "▲▼ MODE   |   ▶ APPLY (NO AI)   |   ◀ CLOSE";
        }

        void Paint(Row r, bool focus, bool chosen, bool active, bool enabled, Color risk, float k)
        {
            r.scale = Mathf.Lerp(r.scale, focus ? 1.05f : 1f, k);
            r.rt.localScale = Vector3.one * r.scale;
            float a = enabled ? 1f : 0.3f;
            r.bg.color = focus ? new Color(risk.r * 0.32f, risk.g * 0.32f, risk.b * 0.32f, 0.95f)
                : chosen ? new Color(risk.r * 0.18f, risk.g * 0.18f, risk.b * 0.18f, 0.95f)
                : new Color(RowBg.r, RowBg.g, RowBg.b, RowBg.a * a);
            r.edge.color = focus ? risk : chosen ? new Color(risk.r, risk.g, risk.b, 0.6f) : new Color(Dim.r, Dim.g, Dim.b, 0.25f * a);
            r.bar.color = new Color(risk.r, risk.g, risk.b, (focus || active ? 1f : 0.55f) * a);
            r.label.color = focus ? Color.white : active ? new Color(1f, 1f, 1f, 0.92f * a) : new Color(Dim.r, Dim.g, Dim.b, a);
            r.sub.color = new Color(Dim.r, Dim.g, Dim.b, 0.9f * a);
            r.dot.enabled = active;   // 지금 실제로 적용 중인 모드 · 레이어
        }

        // ─────────────────────────────────────────────
        //  UI 만들기 (World-Space 캔버스, 앵커 위치는 매 프레임)
        // ─────────────────────────────────────────────
        void Build()
        {
            font = Font.CreateDynamicFontFromOSFont(new[] { "Segoe UI", "Malgun Gothic", "Segoe UI Symbol", "Arial" }, 32);

            var go = new GameObject("FbwSelector", typeof(RectTransform));
            root = go.transform;
            Transform parent = sticks != null && sticks.cockpitRoot != null ? sticks.cockpitRoot : transform;
            root.SetParent(parent, false);
            go.layer = parent.gameObject.layer;
            var canvas = go.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.sortingOrder = 50;
            go.AddComponent<CanvasScaler>().dynamicPixelsPerUnit = 6f;
            ((RectTransform)root).sizeDelta = new Vector2(W, H);
            group = go.AddComponent<CanvasGroup>();
            group.interactable = group.blocksRaycasts = false;

            Rect("Backdrop", root, new Color(0.02f, 0.03f, 0.05f, 0.8f), Vector2.zero, new Vector2(W, H));
            Rect("TopLine", root, new Color(Accent.r, Accent.g, Accent.b, 0.6f), new Vector2(0f, H * 0.5f - 2f), new Vector2(W, 3f));
            Txt(root, "FLY-BY-WIRE", 30, Color.white, new Vector2(0f, H * 0.5f - 34f), new Vector2(W - 40f, 40f), FontStyle.Bold, TextAnchor.MiddleLeft);
            Txt(root, "SAFE ▲", 15, Dim, new Vector2(0f, H * 0.5f - 34f), new Vector2(W - 40f, 30f), FontStyle.Normal, TextAnchor.MiddleRight);

            float lx = -W * 0.5f + 20f + ColW * 0.5f, rx = W * 0.5f - 20f - ColW * 0.5f;
            modeHeader = Txt(root, "MODE", 18, Accent, new Vector2(lx, TopY + 44f), new Vector2(ColW, 26f), FontStyle.Bold, TextAnchor.MiddleLeft);
            layerHeader = Txt(root, "AI LAYER", 18, Dim, new Vector2(rx, TopY + 44f), new Vector2(ColW, 26f), FontStyle.Bold, TextAnchor.MiddleLeft);

            modeRows = new Row[FbwSelectorLogic.Modes.Length];
            for (int i = 0; i < modeRows.Length; i++)
                modeRows[i] = MakeRow("Mode" + i, new Vector2(lx, TopY - i * (RowH + RowGap)), ModeNames[i]);
            layerRows = new Row[FbwSelectorLogic.Layers.Length];
            for (int i = 0; i < layerRows.Length; i++)
                layerRows[i] = MakeRow("Layer" + i, new Vector2(rx, TopY - i * (RowH + RowGap)), FbwSelectorLogic.Layers[i].Label());
            layerOff = Txt(root, "AI OFF\nBCI · LLM · NIL", 22, new Color(1f, 0.35f, 0.3f, 0.95f),
                           new Vector2(rx, TopY - (RowH + RowGap)), new Vector2(ColW, 80f), FontStyle.Bold, TextAnchor.MiddleCenter);
            layerOff.enabled = false;

            float sy = TopY - 4f * (RowH + RowGap) - 4f;
            Txt(root, "RISK ▼", 15, new Color(1f, 0.4f, 0.35f, 0.9f), new Vector2(0f, sy + 22f), new Vector2(W - 40f, 24f), FontStyle.Normal, TextAnchor.MiddleRight);
            Rect("StatusLine", root, new Color(Dim.r, Dim.g, Dim.b, 0.3f), new Vector2(0f, sy), new Vector2(W - 40f, 2f));
            status = Txt(root, "", 19, Color.white, new Vector2(0f, sy - 22f), new Vector2(W - 40f, 26f), FontStyle.Bold, TextAnchor.MiddleLeft);
            badges = Txt(root, "", 17, Dim, new Vector2(0f, sy - 50f), new Vector2(W - 40f, 24f), FontStyle.Normal, TextAnchor.MiddleLeft);
            hint = Txt(root, "", 16, Dim, new Vector2(0f, -H * 0.5f + 18f), new Vector2(W - 40f, 24f), FontStyle.Normal, TextAnchor.MiddleCenter);
        }

        Row MakeRow(string name, Vector2 pos, string label)
        {
            var go = new GameObject(name, typeof(RectTransform));
            var rt = (RectTransform)go.transform;
            rt.SetParent(root, false);
            rt.anchoredPosition = pos;
            rt.sizeDelta = new Vector2(ColW, RowH);
            go.layer = root.gameObject.layer;
            var r = new Row { rt = rt };
            r.edge = Rect("Edge", rt, Dim, Vector2.zero, new Vector2(ColW, RowH));
            r.bg = Rect("Bg", rt, RowBg, Vector2.zero, new Vector2(ColW - 4f, RowH - 4f));
            r.bar = Rect("Risk", rt, Accent, new Vector2(-ColW * 0.5f + 6f, 0f), new Vector2(6f, RowH - 12f));
            r.label = Txt(rt, label, 24, Dim, new Vector2(10f, 14f), new Vector2(ColW - 40f, 32f), FontStyle.Bold, TextAnchor.MiddleLeft);
            r.sub = Txt(rt, "", 14, Dim, new Vector2(10f, -18f), new Vector2(ColW - 40f, 22f), FontStyle.Normal, TextAnchor.MiddleLeft);
            r.dot = Rect("Active", rt, ActiveDot, new Vector2(ColW * 0.5f - 16f, 14f), new Vector2(12f, 12f));
            r.dot.enabled = false;
            return r;
        }

        Image Rect(string name, Transform parent, Color c, Vector2 pos, Vector2 box)
        {
            var go = new GameObject(name, typeof(RectTransform));
            var rt = (RectTransform)go.transform;
            rt.SetParent(parent, false);
            rt.anchoredPosition = pos;
            rt.sizeDelta = box;
            go.layer = parent.gameObject.layer;
            var im = go.AddComponent<Image>();
            im.color = c;
            im.raycastTarget = false;
            return im;
        }

        Text Txt(Transform parent, string s, int size, Color c, Vector2 pos, Vector2 box, FontStyle style, TextAnchor align)
        {
            var go = new GameObject("Text", typeof(RectTransform));
            var rt = (RectTransform)go.transform;
            rt.SetParent(parent, false);
            rt.anchoredPosition = pos;
            rt.sizeDelta = box;
            go.layer = parent.gameObject.layer;
            var t = go.AddComponent<Text>();
            t.font = font;
            t.fontSize = size;
            t.fontStyle = style;
            t.color = c;
            t.text = s;
            t.supportRichText = true;
            t.alignment = align;
            t.horizontalOverflow = HorizontalWrapMode.Overflow;
            t.verticalOverflow = VerticalWrapMode.Overflow;
            t.raycastTarget = false;
            return t;
        }
    }
}
