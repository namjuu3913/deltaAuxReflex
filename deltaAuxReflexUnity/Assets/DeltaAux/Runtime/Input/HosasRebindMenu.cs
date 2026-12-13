using System.Collections.Generic;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem.UI;
using UnityEngine.UI;

namespace DeltaAux.Input
{
    /// <summary>
    /// HOSAS 바인딩 메뉴 (F1 열기/닫기) — 코드로 만드는 uGUI 스크롤 오버레이, 프리팹 연결 필요 없음.
    ///   · [왼손 스틱 지정] / [오른손 스틱 지정]: 누른 뒤 그 스틱의 아무 버튼 → 그 장치를 그 손으로 (같은 모델 2대도 구분)
    ///   · 항목 [바인딩] 클릭 → 조이스틱 버튼 / 축을 움직이면 바로 매핑 (Esc 취소), 축은 [Invert] + 지금 값 막대, [Reset] · [Reset All]
    ///   · 바뀔 때마다 persistentDataPath/hosas_bindings.json 자동 저장 (HosasBindings)
    ///   · 기동 감도: 전체 · 피치 · 요 · 롤 슬라이더 (0.25 ~ 2, 바로 적용 · 저장 — PilotInput.Sensitivity)
    /// 열려 있는 동안 비행 입력은 멈추고(PilotInput.Suspended) 마우스 커서가 보임. 데스크톱 창 전용 (VR 헤드셋 안엔 안 보임).
    /// 씬에 없으면 플레이 시작 때 PilotInput이 있는 씬에 자동으로 붙음.
    /// </summary>
    public sealed class HosasRebindMenu : MonoBehaviour
    {
        public PilotInput input;
        [Tooltip("시작할 때 열어 둠")]
        public bool openOnStart;

        public bool IsOpen { get; private set; }

        Canvas canvas;
        GameObject panel;
        Text status, throttleBtn, reverseBtn;
        Font font;
        readonly List<Row> rows = new List<Row>();
        readonly Slider[] sensSliders = new Slider[4];
        readonly Text[] sensValues = new Text[4];
        static readonly string[] SensNames = { "전체", "피치", "요", "롤" };
        string waitingAction;
        CursorLockMode prevLock;
        bool prevVisible;

        sealed class Row
        {
            public HosasBindings.Item item;
            public Text binding, value;
            public Toggle invert;
            public RectTransform bar;
        }

        static readonly Color Bg = new Color(0.05f, 0.07f, 0.09f, 0.94f);
        static readonly Color RowBg = new Color(1f, 1f, 1f, 0.04f);
        static readonly Color Accent = new Color(0.36f, 0.85f, 0.95f);
        static readonly Color Btn = new Color(0.16f, 0.21f, 0.26f);
        static readonly Color Warn = new Color(1f, 0.78f, 0.3f);

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void AutoAttach()
        {
            if (FindFirstObjectByType<HosasRebindMenu>(FindObjectsInactive.Include) != null) return;
            var pi = FindFirstObjectByType<PilotInput>();
            if (pi == null) return;
            new GameObject("HOSAS Rebind Menu").AddComponent<HosasRebindMenu>().input = pi;
        }

        void Start()
        {
            if (input == null) input = FindFirstObjectByType<PilotInput>();
            HosasBindings.Changed += Refresh;
            if (input != null && input.Hotas != null) input.Hotas.HandAssigned += OnHandAssigned;
            if (input != null) input.SensitivityChanged += OnSensitivityChanged;
            Build();
            panel.SetActive(false);
            if (openOnStart) Open();
        }

        void OnDestroy()
        {
            HosasBindings.Changed -= Refresh;
            if (input != null && input.Hotas != null) input.Hotas.HandAssigned -= OnHandAssigned;
            if (input != null) input.SensitivityChanged -= OnSensitivityChanged;
            if (IsOpen) Close();
        }

        void Update()
        {
            if (!HosasBindings.IsRebinding && KeyBindings.Pressed(KeyBindings.RebindMenu))
            {
                if (IsOpen) Close();
                else Open();
            }
            if (!IsOpen) return;
            Cursor.lockState = CursorLockMode.None;   // 다른 곳에서 다시 잡아도 메뉴 중엔 풀어 둠
            Cursor.visible = true;
            var hotas = input != null ? input.Hotas : null;
            if (hotas != null && input.Suspended) hotas.UpdatePairing();   // (PilotInput도 읽지만 확실히)
            UpdateLive(hotas);
        }

        public void Open()
        {
            if (IsOpen || panel == null) return;
            IsOpen = true;
            panel.SetActive(true);
            prevLock = Cursor.lockState;
            prevVisible = Cursor.visible;
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
            if (input != null)
            {
                input.Suspended = true;
                input.InputLocked = true;
            }
            EnsureEventSystem();
            Refresh();
        }

        public void Close()
        {
            if (!IsOpen) return;
            IsOpen = false;
            HosasBindings.CancelRebind();
            input?.Hotas?.CancelPairing();
            waitingAction = null;
            if (panel != null) panel.SetActive(false);
            if (input != null)
            {
                input.Suspended = false;
                input.InputLocked = false;
            }
            Cursor.lockState = prevLock;
            Cursor.visible = prevVisible;
        }

        // ─────────────────────────────────────────────
        //  동작
        // ─────────────────────────────────────────────
        void BeginPair(HosasHand hand)
        {
            Deselect();
            var hotas = input != null ? input.Hotas : null;
            if (hotas == null) { SetStatus("HOTAS 입력이 꺼져 있습니다 (PilotInputSettings.enableHotas).", Warn); return; }
            HosasBindings.CancelRebind();
            hotas.BeginPairing(hand);
            SetStatus($"{HandName(hand)} 스틱의 아무 버튼이나 누르세요…", Warn);
        }

        void OnHandAssigned(HosasHand hand, UnityEngine.InputSystem.InputDevice d)
        {
            if (IsOpen) SetStatus($"{HandName(hand)} 스틱 = {d.displayName} #{d.deviceId} — 저장됨", Accent);
            Refresh();
        }

        void BeginRebind(Row r)
        {
            Deselect();
            input?.Hotas?.CancelPairing();
            if (input?.Hotas?.Right == null)
            {
                SetStatus("조이스틱이 없습니다. 연결한 뒤 손 지정을 먼저 하세요.", Warn);
                return;
            }
            waitingAction = r.item.action;
            r.binding.text = r.item.isAxis ? "축을 크게 움직이세요…  (Esc 취소)" : r.item.isHat ? "햇을 아무 방향으로 누르세요…  (Esc 취소)" : "버튼을 누르세요…  (Esc 취소)";
            r.binding.color = Warn;
            HosasBindings.StartRebind(r.item.action, changed =>
            {
                waitingAction = null;
                SetStatus(changed ? $"{r.item.label} → {HosasBindings.Describe(r.item.action)} (저장됨)" : "취소됨", changed ? Accent : Color.white);
                Refresh();
            });
        }

        static string HandName(HosasHand h) => h == HosasHand.Left ? "왼손" : "오른손";

        void Refresh()
        {
            if (panel == null) return;
            SyncSensitivity();
            if (throttleBtn != null)
                throttleBtn.text = HosasBindings.Throttle == ThrottleMode.CenterZero
                    ? "전후 축: 중앙 0 (HOSAS 스틱)" : "전후 축: 앞으로만 + 후진 버튼 (HOTAS 레버)";
            if (reverseBtn != null)
                reverseBtn.text = HosasBindings.Reverse == ReverseMode.Hold ? "후진 버튼: 누르는 동안" : "후진 버튼: 토글";
            foreach (var r in rows)
            {
                if (r.item.action == waitingAction) continue;
                r.binding.text = HosasBindings.Describe(r.item.action);
                r.binding.color = HosasBindings.IsOverridden(r.item.action) ? Accent : Color.white;
                if (r.invert != null) r.invert.SetIsOnWithoutNotify(HosasBindings.GetInvert(r.item.action));
            }
            var hotas = input != null ? input.Hotas : null;
            if (hotas != null && hotas.Identifying) return;
            string rs = hotas?.Right != null ? $"{hotas.Right.Device.displayName} #{hotas.Right.Device.deviceId}" : "없음";
            string ls = hotas?.Left != null ? $"{hotas.Left.Device.displayName} #{hotas.Left.Device.deviceId}" : "없음";
            SetStatus($"오른손: {rs}    왼손: {ls}    —  {HosasBindings.FilePath}", new Color(0.75f, 0.8f, 0.85f));
        }

        // ── 기동 감도 ──
        void OnSensitivityChanged(ManeuverSensitivity _) => SyncSensitivity();

        static float Get(ManeuverSensitivity s, int i) => i switch { 0 => s.overall, 1 => s.pitch, 2 => s.yaw, _ => s.roll };

        static ManeuverSensitivity With(ManeuverSensitivity s, int i, float v)
        {
            switch (i)
            {
                case 0: s.overall = v; break;
                case 1: s.pitch = v; break;
                case 2: s.yaw = v; break;
                default: s.roll = v; break;
            }
            return s;
        }

        void SetSensitivity(int i, float v)
        {
            if (input == null) return;
            v = Mathf.Round(v * 20f) / 20f;   // 0.05 단위
            input.Sensitivity = With(input.Sensitivity, i, v);
            SyncSensitivity();
        }

        void SyncSensitivity()
        {
            if (input == null || sensSliders[0] == null) return;
            var s = input.Sensitivity;
            Vector3 g = s.Gain;
            for (int i = 0; i < 4; i++)
            {
                float v = Get(s, i);
                sensSliders[i].SetValueWithoutNotify(v);
                // 축별: 자기 배율 · 최종(전체 × 축) 배율
                sensValues[i].text = i == 0 ? $"x{v:0.00}" : $"x{v:0.00} → {g[i - 1]:0.00}";
            }
        }

        void UpdateLive(HotasDuoSource hotas)
        {
            foreach (var r in rows)
            {
                if (r.value == null) continue;
                float v = hotas != null && !HosasBindings.IsRebinding ? hotas.PreviewAxis(r.item.action) : 0f;
                r.value.text = $"{v:+0.00;-0.00; 0.00}";
                // 막대: 가운데 0, 오른쪽 +
                float x = Mathf.Clamp(v, -1f, 1f);
                r.bar.anchorMin = new Vector2(Mathf.Min(0.5f, 0.5f + x * 0.5f), 0f);
                r.bar.anchorMax = new Vector2(Mathf.Max(0.5f, 0.5f + x * 0.5f), 1f);
            }
        }

        void SetStatus(string text, Color c)
        {
            if (status == null) return;
            status.text = text;
            status.color = c;
        }

        static void Deselect()
        {
            if (EventSystem.current != null) EventSystem.current.SetSelectedGameObject(null);   // 조이스틱 트리거가 UI '제출'로 새지 않게
        }

        static void EnsureEventSystem()
        {
            if (EventSystem.current != null || FindFirstObjectByType<EventSystem>() != null) return;
            var es = new GameObject("EventSystem");
            es.AddComponent<EventSystem>();
            es.AddComponent<InputSystemUIInputModule>();
        }

        // ─────────────────────────────────────────────
        //  UI 만들기
        // ─────────────────────────────────────────────
        void Build()
        {
            font = Font.CreateDynamicFontFromOSFont(new[] { "Malgun Gothic", "맑은 고딕", "Segoe UI", "Arial" }, 16);

            var cgo = new GameObject("HOSAS Rebind Canvas");
            cgo.transform.SetParent(transform, false);
            canvas = cgo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 500;
            var scaler = cgo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = 0.5f;
            cgo.AddComponent<GraphicRaycaster>();

            panel = Box("Panel", cgo.transform, Bg);
            var prt = (RectTransform)panel.transform;
            prt.anchorMin = new Vector2(0.5f, 0.5f);
            prt.anchorMax = new Vector2(0.5f, 0.5f);
            prt.sizeDelta = new Vector2(1180f, 940f);
            var v = panel.AddComponent<VerticalLayoutGroup>();
            v.padding = new RectOffset(22, 22, 18, 18);
            v.spacing = 10f;
            v.childControlWidth = v.childControlHeight = true;
            v.childForceExpandHeight = false;

            var title = Label(panel.transform, "HOSAS 바인딩   (F1 닫기 · 바뀌면 자동 저장)", 26, Accent, TextAnchor.MiddleLeft);
            Layout(title.gameObject, 36f);

            var top = HRow(panel.transform, 44f);
            MakeButton(top, "왼손 스틱 지정", 200f, () => BeginPair(HosasHand.Left));
            MakeButton(top, "오른손 스틱 지정", 200f, () => BeginPair(HosasHand.Right));
            Spacer(top);
            MakeButton(top, "Reset All", 140f, () => { HosasBindings.ResetAll(); SetStatus("전체 기본값으로 (저장됨)", Accent); });
            MakeButton(top, "닫기", 110f, Close);

            // HOTAS 옵션: 전후 축 해석 · 후진 버튼 방식 (바뀌면 바로 저장)
            var opts = HRow(panel.transform, 40f);
            var ol = Label(opts, "HOTAS:", 15, new Color(0.75f, 0.8f, 0.85f), TextAnchor.MiddleLeft);
            Width(ol.gameObject, 70f);
            throttleBtn = MakeButton(opts, "", 360f, () =>
            {
                HosasBindings.SetThrottleMode(HosasBindings.Throttle == ThrottleMode.CenterZero ? ThrottleMode.ForwardOnlyWithReverse : ThrottleMode.CenterZero);
                SetStatus(HosasBindings.Throttle == ThrottleMode.CenterZero
                    ? "전후 축 = 중앙 0 (HOSAS 스틱): 밀면 전진, 당기면 후진"
                    : "전후 축 = 쓰로틀 레버: 맨 아래 정지, 밀면 전진, 후진 버튼으로 후진 — Surge 축을 레버에 바인딩하세요", Accent);
            }).GetComponentInChildren<Text>();
            reverseBtn = MakeButton(opts, "", 240f, () =>
            {
                HosasBindings.SetReverseMode(HosasBindings.Reverse == ReverseMode.Hold ? ReverseMode.Toggle : ReverseMode.Hold);
            }).GetComponentInChildren<Text>();

            // 기동 감도 (회전 축 배율 — 모든 장치 공통, 바로 적용 · 저장)
            var sensTop = HRow(panel.transform, 40f);
            var sl = Label(sensTop, "기동 감도:", 15, new Color(0.75f, 0.8f, 0.85f), TextAnchor.MiddleLeft);
            Width(sl.gameObject, 90f);
            MakeSensitivity(sensTop, 0, 360f);
            var sensHint = Label(sensTop, "1 미만 = 느리고 정밀 · 1 초과 = 조금만 밀어도 빠르게 (최대 회전 속도는 기체 그대로)", 13,
                new Color(0.65f, 0.7f, 0.75f), TextAnchor.MiddleLeft);
            sensHint.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
            MakeButton(sensTop, "기본값", 100f, () =>
            {
                input?.ResetSensitivity();
                SyncSensitivity();
                SetStatus("기동 감도 기본값으로", Accent);
            });
            var sensAxes = HRow(panel.transform, 40f);
            var sp = new GameObject("Indent", typeof(RectTransform));
            sp.transform.SetParent(sensAxes, false);
            Width(sp, 90f);
            for (int i = 1; i < 4; i++) MakeSensitivity(sensAxes, i, 220f);
            if (input == null) SetSensitivityInteractable(false);

            status = Label(panel.transform, "", 15, Color.white, TextAnchor.MiddleLeft);
            Layout(status.gameObject, 26f);

            var hint = Label(panel.transform,
                "항목의 바인딩을 클릭 → 조이스틱 버튼을 누르거나 축을 크게 움직이면 바로 매핑. Esc = 취소. 버튼 항목은 스틱 축 · 슬라이더를 무시하고, 축 항목은 버튼을 무시합니다.",
                14, new Color(0.65f, 0.7f, 0.75f), TextAnchor.MiddleLeft);
            Layout(hint.gameObject, 40f);

            // 스크롤 영역
            var scrollGo = Box("Scroll", panel.transform, new Color(0f, 0f, 0f, 0.25f));
            var sle = scrollGo.AddComponent<LayoutElement>();
            sle.flexibleHeight = 1f;
            var scroll = scrollGo.AddComponent<ScrollRect>();
            scroll.horizontal = false;
            scroll.scrollSensitivity = 40f;
            var viewport = Box("Viewport", scrollGo.transform, new Color(0, 0, 0, 0.01f));
            Stretch((RectTransform)viewport.transform);
            viewport.AddComponent<RectMask2D>();
            var content = new GameObject("Content", typeof(RectTransform));
            content.transform.SetParent(viewport.transform, false);
            var crt = (RectTransform)content.transform;
            crt.anchorMin = new Vector2(0f, 1f);
            crt.anchorMax = new Vector2(1f, 1f);
            crt.pivot = new Vector2(0.5f, 1f);
            crt.sizeDelta = Vector2.zero;
            var cv = content.AddComponent<VerticalLayoutGroup>();
            cv.padding = new RectOffset(8, 8, 8, 8);
            cv.spacing = 4f;
            cv.childControlWidth = cv.childControlHeight = true;
            cv.childForceExpandHeight = false;
            content.AddComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;
            scroll.viewport = (RectTransform)viewport.transform;
            scroll.content = crt;

            string group = null;
            foreach (var it in HosasBindings.Items)
            {
                if (it.group != group)
                {
                    group = it.group;
                    var g = Label(content.transform, group, 18, Accent, TextAnchor.LowerLeft);
                    Layout(g.gameObject, 34f);
                }
                rows.Add(MakeRow(content.transform, it));
            }
        }

        void SetSensitivityInteractable(bool on)
        {
            foreach (var s in sensSliders)
                if (s != null) s.interactable = on;
        }

        /// <summary>감도 슬라이더 한 개: [이름] [슬라이더] [값].</summary>
        void MakeSensitivity(Transform row, int i, float sliderWidth)
        {
            var name = Label(row, SensNames[i], 15, Color.white, TextAnchor.MiddleRight);
            Width(name.gameObject, 40f);
            int idx = i;
            sensSliders[i] = MakeSlider(row, sliderWidth, ManeuverSensitivity.Min, ManeuverSensitivity.Max, v => SetSensitivity(idx, v));
            sensValues[i] = Label(row, "", 14, Accent, TextAnchor.MiddleLeft);
            Width(sensValues[i].gameObject, i == 0 ? 60f : 100f);
        }

        Slider MakeSlider(Transform parent, float width, float min, float max, UnityEngine.Events.UnityAction<float> onChange)
        {
            var go = new GameObject("Slider", typeof(RectTransform));
            go.transform.SetParent(parent, false);
            Width(go, width);
            var bg = Box("Background", go.transform, Btn);
            var bgrt = (RectTransform)bg.transform;
            bgrt.anchorMin = new Vector2(0f, 0.4f);
            bgrt.anchorMax = new Vector2(1f, 0.6f);
            bgrt.offsetMin = new Vector2(8f, 0f);
            bgrt.offsetMax = new Vector2(-8f, 0f);
            var fillArea = new GameObject("Fill Area", typeof(RectTransform));
            fillArea.transform.SetParent(go.transform, false);
            var fart = (RectTransform)fillArea.transform;
            fart.anchorMin = new Vector2(0f, 0.4f);
            fart.anchorMax = new Vector2(1f, 0.6f);
            fart.offsetMin = new Vector2(8f, 0f);
            fart.offsetMax = new Vector2(-8f, 0f);
            var fill = Box("Fill", fillArea.transform, new Color(Accent.r, Accent.g, Accent.b, 0.6f));
            Stretch((RectTransform)fill.transform);
            var handleArea = new GameObject("Handle Slide Area", typeof(RectTransform));
            handleArea.transform.SetParent(go.transform, false);
            var hart = (RectTransform)handleArea.transform;
            Stretch(hart);
            hart.offsetMin = new Vector2(8f, 6f);
            hart.offsetMax = new Vector2(-8f, -6f);
            var handle = Box("Handle", handleArea.transform, Accent);
            var hrt = (RectTransform)handle.transform;
            hrt.anchorMin = new Vector2(0f, 0f);
            hrt.anchorMax = new Vector2(0f, 1f);
            hrt.sizeDelta = new Vector2(14f, 0f);
            var s = go.AddComponent<Slider>();
            s.fillRect = (RectTransform)fill.transform;
            s.handleRect = hrt;
            s.targetGraphic = handle.GetComponent<Image>();
            s.direction = Slider.Direction.LeftToRight;
            s.minValue = min;
            s.maxValue = max;
            s.navigation = new Navigation { mode = Navigation.Mode.None };
            s.SetValueWithoutNotify(1f);
            s.onValueChanged.AddListener(onChange);
            return s;
        }

        Row MakeRow(Transform parent, HosasBindings.Item it)
        {
            var r = new Row { item = it };
            var row = HRow(parent, 40f);
            row.GetComponent<Image>().color = RowBg;

            var lab = Label(row, it.label, 15, Color.white, TextAnchor.MiddleLeft);
            Width(lab.gameObject, 360f);

            var bind = MakeButton(row, "", 380f, () => BeginRebind(r));
            r.binding = bind.GetComponentInChildren<Text>();
            r.binding.alignment = TextAnchor.MiddleLeft;

            if (it.isAxis)
            {
                var t = MakeToggle(row, "Invert", 110f, on => HosasBindings.SetInvert(it.action, on));
                r.invert = t;
                // 지금 값 (반전 · 데드존 반영) — 막대 + 숫자
                var barBg = Box("Value", row, new Color(1f, 1f, 1f, 0.08f));
                Width(barBg, 110f);
                var bar = Box("Bar", barBg.transform, Accent);
                r.bar = (RectTransform)bar.transform;
                r.bar.offsetMin = new Vector2(0f, 12f);
                r.bar.offsetMax = new Vector2(0f, -12f);
                r.value = Label(row, "", 14, new Color(0.8f, 0.85f, 0.9f), TextAnchor.MiddleRight);
                Width(r.value.gameObject, 56f);
            }
            else
            {
                Spacer(row);
            }
            MakeButton(row, "Reset", 80f, () => { HosasBindings.ResetAction(it.action); SetStatus($"{it.label} 기본값으로 (저장됨)", Accent); });
            return r;
        }

        // ── 작은 UI 조각들 ──
        GameObject Box(string name, Transform parent, Color c)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(Image));
            go.transform.SetParent(parent, false);
            go.GetComponent<Image>().color = c;
            return go;
        }

        static void Stretch(RectTransform rt)
        {
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = rt.offsetMax = Vector2.zero;
        }

        Text Label(Transform parent, string text, int size, Color c, TextAnchor anchor)
        {
            var go = new GameObject("Text", typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var t = go.AddComponent<Text>();
            t.font = font;
            t.fontSize = size;
            t.color = c;
            t.alignment = anchor;
            t.text = text;
            t.horizontalOverflow = HorizontalWrapMode.Wrap;
            t.verticalOverflow = VerticalWrapMode.Truncate;
            return t;
        }

        Transform HRow(Transform parent, float height)
        {
            var go = Box("Row", parent, new Color(0, 0, 0, 0));
            var h = go.AddComponent<HorizontalLayoutGroup>();
            h.spacing = 8f;
            h.padding = new RectOffset(8, 8, 3, 3);
            h.childControlWidth = h.childControlHeight = true;
            h.childForceExpandWidth = false;
            h.childAlignment = TextAnchor.MiddleLeft;
            Layout(go, height);
            return go.transform;
        }

        static void Layout(GameObject go, float height)
        {
            var le = go.GetComponent<LayoutElement>() ?? go.AddComponent<LayoutElement>();
            le.minHeight = le.preferredHeight = height;
        }

        static void Width(GameObject go, float w)
        {
            var le = go.GetComponent<LayoutElement>() ?? go.AddComponent<LayoutElement>();
            le.minWidth = le.preferredWidth = w;
        }

        static void Spacer(Transform parent)
        {
            var go = new GameObject("Spacer", typeof(RectTransform));
            go.transform.SetParent(parent, false);
            go.AddComponent<LayoutElement>().flexibleWidth = 1f;
        }

        Button MakeButton(Transform parent, string text, float width, UnityEngine.Events.UnityAction onClick)
        {
            var go = Box("Button", parent, Btn);
            Width(go, width);
            var b = go.AddComponent<Button>();
            b.navigation = new Navigation { mode = Navigation.Mode.None };
            var cb = b.colors;
            cb.highlightedColor = new Color(1.3f, 1.3f, 1.3f);
            cb.pressedColor = new Color(0.8f, 0.8f, 0.8f);
            b.colors = cb;
            b.onClick.AddListener(onClick);
            var t = Label(go.transform, text, 15, Color.white, TextAnchor.MiddleCenter);
            var rt = (RectTransform)t.transform;
            Stretch(rt);
            rt.offsetMin = new Vector2(10f, 0f);
            rt.offsetMax = new Vector2(-10f, 0f);
            return b;
        }

        Toggle MakeToggle(Transform parent, string text, float width, UnityEngine.Events.UnityAction<bool> onChange)
        {
            var go = new GameObject("Toggle", typeof(RectTransform));
            go.transform.SetParent(parent, false);
            Width(go, width);
            var box = Box("Box", go.transform, Btn);
            var brt = (RectTransform)box.transform;
            brt.anchorMin = brt.anchorMax = new Vector2(0f, 0.5f);
            brt.pivot = new Vector2(0f, 0.5f);
            brt.sizeDelta = new Vector2(24f, 24f);
            var check = Box("Check", box.transform, Accent);
            var crt = (RectTransform)check.transform;
            Stretch(crt);
            crt.offsetMin = new Vector2(5f, 5f);
            crt.offsetMax = new Vector2(-5f, -5f);
            var lab = Label(go.transform, text, 14, Color.white, TextAnchor.MiddleLeft);
            var lrt = (RectTransform)lab.transform;
            Stretch(lrt);
            lrt.offsetMin = new Vector2(32f, 0f);
            var t = go.AddComponent<Toggle>();
            t.targetGraphic = box.GetComponent<Image>();
            t.graphic = check.GetComponent<Image>();
            t.navigation = new Navigation { mode = Navigation.Mode.None };
            t.isOn = false;
            t.onValueChanged.AddListener(onChange);
            return t;
        }
    }
}
