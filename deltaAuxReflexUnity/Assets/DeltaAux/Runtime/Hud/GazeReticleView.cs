using DeltaAux.Combat;
using DeltaAux.Input;
using UnityEngine;
using UnityEngine.UI;

namespace DeltaAux.Hud
{
    /// <summary>
    /// Shows the gaze reticle (Y shape, like Godot gaze_reticle.gd) directly on the spherical monitor surface.
    /// Drawn on an AR cube face it gets clipped or stretched at face edges (±45°) and looks angular, so a small canvas
    /// (MonitorUiCanvas + curved UI shader) on the monitor sphere in the gaze direction is moved to that direction every frame.
    ///   · aim circle = GazeTracker.AimDirection (snaps to the lock target if there is one, red bars · "HMD LOCK")
    ///   · actual gaze position while snapped = small dot
    ///   · small HMD gauges (HmdGauges): left/right horizontal remaining bars (left Vulcan · right railgun, shrink inward as used · color change) + ground indicator (rotates with gravity)
    /// CockpitDisplay attaches it automatically in cockpit mode. When present, TacticalHud does not draw the Y on the AR faces.
    /// </summary>
    [DefaultExecutionOrder(120)]
    public sealed class GazeReticleView : MonoBehaviour
    {
        [Tooltip("Y radius (°) — Godot 46 px @ 1080 px / 80°")]
        public float radiusDeg = 3.4f;
        public float radius = CockpitPanelsFactory.UiRadius - 0.02f;   // slightly in front of the UI canvases
        [Tooltip("Perspective: when snapped to the lock target, match depth to its distance (m) (apparent size unchanged). 0 = always on the monitor surface")]
        public float maxDepth = 200f;
        [Tooltip("Small gauges beside the reticle (remaining bars · ground indicator)")]
        public bool showGauges = true;

        static readonly Color Bar = new Color(0.94f, 0.97f, 1f, 0.7f), Tick = new Color(0.94f, 0.97f, 1f, 0.55f),
            BarLocked = new Color(1f, 0.18f, 0.18f, 0.55f), TickLocked = new Color(0.3f, 0.6f, 1f, 0.6f),
            BarInner = new Color(1f, 1f, 1f, 0.35f);
        const float R = 100f;   // radius in canvas units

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

        /// <summary>Whether the reticle is currently visible.</summary>
        public bool Visible => reticle != null && reticle.gameObject.activeSelf;
        public MonitorUiCanvas Reticle => reticle;
        /// <summary>Left (Vulcan) · right (railgun) remaining bar fill — left uses anchorMin.x = 1 - remaining (anchored at the inner (right) end).</summary>
        public RectTransform GunFill => gunFill;
        public RectTransform RifleFill => rifleFill;
        public Graphic GunGraphic => gunImg;
        public Graphic RifleGraphic => rifleImg;
        /// <summary>Ground indicator (localRotation · Vector3.down = ground direction) · intensity.</summary>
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

        /// <summary>Small HMD gauges (HmdGauges sizes, multiples of R).</summary>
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
            float ringR = R * HmdGauges.DownRadius / 1.04f, dr = ringR * 1.04f, span = HmdGauges.GroundSpan;   // same shape as the central HUD ground indicator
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
                a.x = 1f - gun;                   // left bar: anchored at the inner (right) end
                gunFill.anchorMin = a;
                var b = rifleFill.anchorMax;
                b.x = rifle;                      // right bar: anchored at the inner (left) end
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
            rt.sizeDelta = new Vector2(d.magnitude + w, w);   // extend the ends by the width for a rounded-cap look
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

            // depth: the target distance if snapped, otherwise the monitor surface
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

        /// <summary>World direction → on the monitor sphere (yaw · pitch relative to the monitor origin = eye).</summary>
        void Place(MonitorUiCanvas c, Vector3 worldDir, float depth)
        {
            if (!Mathf.Approximately(c.radius, depth))
            {
                float k = depth / c.radius;
                c.radius = depth;
                c.transform.localScale *= k;   // keeps the apparent size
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
