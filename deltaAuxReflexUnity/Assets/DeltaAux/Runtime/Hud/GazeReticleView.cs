using DeltaAux.Combat;
using DeltaAux.Input;
using UnityEngine;
using UnityEngine.UI;

namespace DeltaAux.Hud
{
    /// <summary>
    /// 시선 조준선(Y자, Godot gaze_reticle.gd 모양)을 구형 모니터 면 위에 직접 띄운다.
    /// AR 큐브 면에 그리면 면 경계(±45°)에서 잘리거나 늘어나 각져 보이므로, 시선 방향의 모니터 구면에
    /// 작은 캔버스(MonitorUiCanvas + 곡면 UI 셰이더)를 붙여 매 프레임 그 방향으로 옮긴다.
    ///   · 조준 서클 = GazeTracker.AimDirection (락온 대상이 있으면 그 적에 붙음, 빨간 막대 · "HMD LOCK")
    ///   · 붙어 있는 동안 실제 시선 위치 = 작은 점
    ///   · 소형 HMD 계기 (HmdGauges): 좌우 수평 잔량 바(왼쪽 발칸 · 오른쪽 레일건, 쓸수록 안쪽으로 · 색 변화) + 지면 표시(중력 방향으로 돎)
    /// CockpitDisplay가 콕핏 모드에서 자동으로 붙인다. 이게 있으면 TacticalHud는 AR 면에 Y자를 그리지 않음.
    /// </summary>
    [DefaultExecutionOrder(120)]
    public sealed class GazeReticleView : MonoBehaviour
    {
        [Tooltip("Y자 반경 (°) — Godot 46 px @ 1080 px / 80°")]
        public float radiusDeg = 3.4f;
        public float radius = CockpitPanelsFactory.UiRadius - 0.02f;   // UI 캔버스보다 살짝 앞
        [Tooltip("원근감: 락온 대상에 붙으면 그 거리(m)까지 깊이를 맞춤 (보이는 크기는 그대로). 0이면 늘 모니터 면")]
        public float maxDepth = 200f;
        [Tooltip("조준선 옆 소형 계기 (잔량 바 · 지면 표시)")]
        public bool showGauges = true;

        static readonly Color Bar = new Color(0.94f, 0.97f, 1f, 0.7f), Tick = new Color(0.94f, 0.97f, 1f, 0.55f),
            BarLocked = new Color(1f, 0.18f, 0.18f, 0.55f), TickLocked = new Color(0.3f, 0.6f, 1f, 0.6f),
            BarInner = new Color(1f, 1f, 1f, 0.35f);
        const float R = 100f;   // 캔버스 단위 반경

        GazeTracker gaze;
        CockpitDisplay display;
        MonitorUiCanvas reticle, dot;
        Image[] bars = new Image[3], ticks = new Image[6];
        Image dotImg;
        Text label;
        bool lastLocked;
        ShipWeapons weapons;
        RectTransform gunFill, rifleFill, downMarker, gauges;
        Image gunImg, rifleImg;
        CanvasGroup downGroup;

        /// <summary>지금 조준선이 보이는가.</summary>
        public bool Visible => reticle != null && reticle.gameObject.activeSelf;
        public MonitorUiCanvas Reticle => reticle;
        /// <summary>왼쪽(발칸) · 오른쪽(레일건) 잔량 바 채움 — 왼쪽은 anchorMin.x = 1 - 잔량 (오른쪽 = 안쪽 끝 고정).</summary>
        public RectTransform GunFill => gunFill;
        public RectTransform RifleFill => rifleFill;
        public Graphic GunGraphic => gunImg;
        public Graphic RifleGraphic => rifleImg;
        /// <summary>지면 표시 (localRotation · Vector3.down = 땅 방향) · 세기.</summary>
        public RectTransform DownMarker => downMarker;
        public CanvasGroup DownGroup => downGroup;

        void Start()
        {
            gaze = GetComponent<GazeTracker>();
            display = GetComponent<CockpitDisplay>();
            weapons = GetComponent<ShipWeapons>();
        }

        void Build(Transform pivot)
        {
            Material mat = null;
            var anyUi = pivot.root.GetComponentInChildren<MonitorUiCanvas>(true);
            if (anyUi != null) mat = anyUi.uiMaterial;
            if (mat == null) mat = MonitorUiCanvas.CreateTempMaterial();
            float scale = radius * radiusDeg * Mathf.Deg2Rad / R;

            var rt = CockpitPanelsFactory.AddCanvas(pivot, "Gaze Reticle", 0f, 0f, new Vector2(R * 5f, R * 3f), scale, false, mat);
            reticle = rt.GetComponent<MonitorUiCanvas>();
            reticle.radius = radius;
            reticle.Apply();
            float thick = R * 0.095f;
            for (int i = 0; i < 3; i++)
            {
                float deg = new[] { -150f, -30f, 90f }[i];
                var d = new Vector2(Mathf.Cos(deg * Mathf.Deg2Rad), Mathf.Sin(deg * Mathf.Deg2Rad));
                bars[i] = Bar_(rt, $"Bar{i}", d * R * 0.34f, d * R, thick, Bar);
                Bar_(bars[i].rectTransform, "Inner", Vector2.zero, Vector2.zero, thick * 0.42f, BarInner, inner: true);
            }
            for (int i = 0; i < 6; i++)
            {
                float a = (-90f + 60f * i) * Mathf.Deg2Rad;
                var d = new Vector2(Mathf.Cos(a), Mathf.Sin(a));
                ticks[i] = Bar_(rt, $"Tick{i}", d * R * 0.11f, d * R * 0.21f, 3.3f, Tick);
            }
            var lgo = new GameObject("Label", typeof(RectTransform));
            lgo.layer = rt.gameObject.layer;
            var lrt = (RectTransform)lgo.transform;
            lrt.SetParent(rt, false);
            lrt.anchoredPosition = new Vector2(R * 0.55f + 60f, R * 0.75f);
            lrt.sizeDelta = new Vector2(160f, 30f);
            label = lgo.AddComponent<Text>();
            label.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            label.fontSize = 24;
            label.alignment = TextAnchor.MiddleLeft;
            label.horizontalOverflow = HorizontalWrapMode.Overflow;
            label.raycastTarget = false;
            BuildGauges(rt);
            reticle.Conform();

            var drt = CockpitPanelsFactory.AddCanvas(pivot, "Gaze Dot", 0f, 0f, new Vector2(20f, 20f), scale, false, mat);
            dot = drt.GetComponent<MonitorUiCanvas>();
            dot.radius = radius;
            dot.Apply();
            dotImg = Bar_(drt, "Dot", new Vector2(-2.7f, 0f), new Vector2(2.7f, 0f), 5.4f, TickLocked);
            dot.Conform();
            reticle.gameObject.SetActive(false);
            dot.gameObject.SetActive(false);
        }

        /// <summary>소형 HMD 계기 (HmdGauges 치수, R 배수).</summary>
        void BuildGauges(RectTransform rt)
        {
            gauges = Node(rt, "Gauges", Vector2.zero, Vector2.zero);
            float t = R * HmdGauges.BarThick, len = R * (HmdGauges.BarOuter - HmdGauges.BarInner);
            foreach (bool left in new[] { true, false })
            {
                float s = left ? -1f : 1f;
                var track = Node(gauges, left ? "GunBar" : "RifleBar", new Vector2(s * R * (HmdGauges.BarInner + HmdGauges.BarOuter) * 0.5f, 0f), new Vector2(len, t));
                track.gameObject.AddComponent<Image>().color = HmdGauges.Track;
                track.GetComponent<Image>().raycastTarget = false;
                var fill = Node(track, "Fill", Vector2.zero, Vector2.zero);
                fill.anchorMin = Vector2.zero;
                fill.anchorMax = Vector2.one;
                fill.offsetMin = fill.offsetMax = Vector2.zero;
                var img = fill.gameObject.AddComponent<Image>();
                img.raycastTarget = false;
                var mid = Node(track, "Tick50", Vector2.zero, new Vector2(2f, t * 1.8f));
                mid.gameObject.AddComponent<Image>().color = new Color(1f, 1f, 1f, 0.35f);
                mid.GetComponent<Image>().raycastTarget = false;
                if (left) { gunFill = fill; gunImg = img; }
                else { rifleFill = fill; rifleImg = img; }
            }
            downMarker = Node(gauges, "DownMarker", Vector2.zero, new Vector2(R * 3f, R * 3f));
            downGroup = downMarker.gameObject.AddComponent<CanvasGroup>();
            downGroup.interactable = downGroup.blocksRaycasts = false;
            float ringR = R * HmdGauges.DownRadius / 1.04f, dr = ringR * 1.04f, span = HmdGauges.GroundSpan;   // 중앙 HUD 지면 표시와 같은 모양
            for (int i = 0; i < 10; i++)
            {
                float a0 = (-90f - span + 2f * span * i / 10f) * Mathf.Deg2Rad, a1 = (-90f - span + 2f * span * (i + 1) / 10f) * Mathf.Deg2Rad;
                Bar_(downMarker, $"Arc{i}", new Vector2(Mathf.Cos(a0), Mathf.Sin(a0)) * dr, new Vector2(Mathf.Cos(a1), Mathf.Sin(a1)) * dr, 5f, HmdGauges.Ground);
            }
            for (int i = 0; i <= 6; i++)
            {
                float a = (-90f - span + 2f * span * i / 6f) * Mathf.Deg2Rad;
                var d = new Vector2(Mathf.Cos(a), Mathf.Sin(a));
                Bar_(downMarker, $"Hatch{i}", d * dr, d * (dr + ringR * HmdGauges.HatchLen) + new Vector2(-d.y, d.x) * ringR * HmdGauges.HatchSlant, 2.5f, HmdGauges.GroundHatch);
            }
            float cw = ringR * HmdGauges.ChevronHalf;
            for (int k = 0; k < 2; k++)
            {
                float c0 = ringR * (HmdGauges.ChevronInner + 0.02f + k * HmdGauges.ChevronGap), c1 = c0 + ringR * 0.1f;
                Bar_(downMarker, $"ChevronL{k}", new Vector2(-cw, -c0), new Vector2(0f, -c1), 5f, HmdGauges.Ground);
                Bar_(downMarker, $"ChevronR{k}", new Vector2(cw, -c0), new Vector2(0f, -c1), 5f, HmdGauges.Ground);
            }
        }

        static RectTransform Node(RectTransform parent, string name, Vector2 pos, Vector2 size)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.layer = parent.gameObject.layer;
            var rt = (RectTransform)go.transform;
            rt.SetParent(parent, false);
            rt.anchoredPosition = pos;
            rt.sizeDelta = size;
            return rt;
        }

        void UpdateGauges()
        {
            if (gauges.gameObject.activeSelf != showGauges) gauges.gameObject.SetActive(showGauges);
            if (!showGauges) return;
            bool hasW = weapons != null;
            if (gunFill.parent.gameObject.activeSelf != hasW)
            {
                gunFill.parent.gameObject.SetActive(hasW);
                rifleFill.parent.gameObject.SetActive(hasW);
            }
            if (hasW)
            {
                int cur = (int)weapons.Current;
                float gun = Mathf.Clamp01(HmdGauges.Gun(weapons, Time.time, out Color gc));
                float rifle = Mathf.Clamp01(HmdGauges.Rifle(weapons, out Color rc));
                var a = gunFill.anchorMin;
                a.x = 1f - gun;                   // 왼쪽 바: 안쪽(오른쪽) 끝 고정
                gunFill.anchorMin = a;
                var b = rifleFill.anchorMax;
                b.x = rifle;                      // 오른쪽 바: 안쪽(왼쪽) 끝 고정
                rifleFill.anchorMax = b;
                gunImg.color = cur == 0 ? gc : new Color(gc.r, gc.g, gc.b, gc.a * 0.4f);
                rifleImg.color = cur == 1 || cur == (int)Weapon.Cannon ? rc : new Color(rc.r, rc.g, rc.b, rc.a * 0.4f);
            }
            float ang = HmdGauges.DownAngle(reticle.transform, out float k);
            downMarker.localRotation = Quaternion.Euler(0f, 0f, ang);
            downGroup.alpha = k;
        }

        static Image Bar_(RectTransform parent, string name, Vector2 a, Vector2 b, float w, Color col, bool inner = false)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.layer = parent.gameObject.layer;
            var rt = (RectTransform)go.transform;
            rt.SetParent(parent, false);
            var img = go.AddComponent<Image>();
            img.color = col;
            img.raycastTarget = false;
            if (inner)
            {
                rt.anchorMin = new Vector2(0f, 0.5f);
                rt.anchorMax = new Vector2(1f, 0.5f);
                rt.sizeDelta = new Vector2(-w, w);
                rt.anchoredPosition = Vector2.zero;
                return img;
            }
            Vector2 d = b - a;
            rt.anchoredPosition = (a + b) * 0.5f;
            rt.sizeDelta = new Vector2(d.magnitude + w, w);   // 끝을 두께만큼 늘려 둥근 끝 느낌
            rt.localRotation = Quaternion.Euler(0f, 0f, Mathf.Atan2(d.y, d.x) * Mathf.Rad2Deg);
            return img;
        }

        void LateUpdate()
        {
            if (gaze == null || display == null || !display.Built || display.Pivot == null) return;
            if (reticle == null) Build(display.Pivot);
            bool show = gaze.Held && gaze.IsActive;
            if (reticle.gameObject.activeSelf != show) reticle.gameObject.SetActive(show);
            bool locked = show && gaze.IsSnapped;
            if (dot.gameObject.activeSelf != locked) dot.gameObject.SetActive(locked);
            if (!show) return;

            // 깊이: 대상에 붙어 있으면 그 거리, 아니면 모니터 면
            float depth = radius;
            var snap = locked ? gaze.SnapTarget?.Invoke() : null;
            if (snap.HasValue && maxDepth > radius) depth = Mathf.Clamp(Vector3.Distance(snap.Value, display.Pivot.position), radius, maxDepth);
            Place(reticle, gaze.AimDirection, depth);
            if (locked) Place(dot, gaze.GazeDirection, depth);
            UpdateGauges();
            if (locked != lastLocked || label.text.Length == 0)
            {
                lastLocked = locked;
                foreach (var b in bars) b.color = locked ? BarLocked : Bar;
                foreach (var t in ticks) t.color = locked ? TickLocked : Tick;
                label.text = locked ? "HMD LOCK" : "HMD";
                label.color = locked ? new Color(BarLocked.r, BarLocked.g, BarLocked.b, 0.9f) : new Color(Tick.r, Tick.g, Tick.b, 0.8f);
            }
        }

        /// <summary>월드 방향 → 모니터 구면 위 (모니터 원점 = 눈 기준 yaw · pitch).</summary>
        void Place(MonitorUiCanvas c, Vector3 worldDir, float depth)
        {
            if (!Mathf.Approximately(c.radius, depth))
            {
                float k = depth / c.radius;
                c.radius = depth;
                c.transform.localScale *= k;   // 보이는 크기 그대로
            }
            Vector3 d = display.Pivot.InverseTransformDirection(worldDir);
            if (d.sqrMagnitude < 1e-8f) return;
            d.Normalize();
            c.yawDeg = Mathf.Atan2(d.x, d.z) * Mathf.Rad2Deg;
            c.pitchDeg = Mathf.Clamp(Mathf.Asin(Mathf.Clamp(d.y, -1f, 1f)) * Mathf.Rad2Deg, -89f, 89f);
            c.Apply();
        }
    }
}
