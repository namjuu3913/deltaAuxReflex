using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UI;

namespace DeltaAux.Hud
{
    /// <summary>
    /// One HUD drawing surface = canvas + vector pen + text pool.
    ///   · HudSpace        hull-fixed, far-floated world-space plane (collimated HUD · AR cube faces)
    ///   · HudPanelSurface Screen Space - Camera canvas captured into a RenderTexture by a dedicated orthographic camera (curved cockpit panels)
    /// Coordinates are canvas units, origin = canvas center, y up is +. TacticalHud draws with the same code, only switching the target.
    /// </summary>
    public abstract class HudSurface
    {
        public RectTransform root { get; private set; }
        public HudPen pen { get; private set; }
        public Material overlay { get; private set; }

        Font font;
        readonly List<Text> texts = new List<Text>();
        int used;

        /// <summary>Canvas size (units).</summary>
        public Vector2 Size => root != null ? root.rect.size : Vector2.zero;

        /// <summary>Called by derived classes after creating the canvas: prepares pen · text material · font.</summary>
        protected void InitContent(RectTransform canvasRoot, Vector2 penSize)
        {
            root = canvasRoot;
            overlay = new Material(OverlayBase()) { name = "HudOverlay" };
            overlay.SetInt("unity_GUIZTestMode", (int)CompareFunction.Always);   // always on top of other objects
            overlay.renderQueue = (int)RenderQueue.Overlay;

            var penGo = new GameObject("Pen", typeof(RectTransform), typeof(CanvasRenderer), typeof(HudPen));
            penGo.layer = root.gameObject.layer;
            var prt = (RectTransform)penGo.transform;
            prt.SetParent(root, false);
            prt.sizeDelta = penSize;
            pen = penGo.GetComponent<HudPen>();
            pen.material = overlay;
            pen.raycastTarget = false;
            OnGraphicCreated(pen);

            // same system monospace font as the Godot HUD (no external file). Falls back to Unity's default font
            font = Font.CreateDynamicFontFromOSFont(new[] { "Consolas", "Cascadia Mono", "DejaVu Sans Mono", "Courier New" }, 16);
            if (font == null) font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
        }

        /// <summary>Base for the pen · text materials (default = UI default material). Spherical surfaces use the curved UI shader.</summary>
        protected virtual Material OverlayBase() => Canvas.GetDefaultCanvasMaterial();

        /// <summary>Called whenever a pen · text object is created (spherical surfaces attach mesh subdivision).</summary>
        protected virtual void OnGraphicCreated(Graphic g) { }

        public void SetVisible(bool v)
        {
            if (root != null && root.gameObject.activeSelf != v) root.gameObject.SetActive(v);
        }

        /// <summary>Frame start: clears pen · text.</summary>
        public void Begin()
        {
            pen.Begin();
            used = 0;
        }

        /// <summary>Frame end: hides unused text · updates meshes.</summary>
        public void End()
        {
            for (int i = used; i < texts.Count; i++)
                if (texts[i].enabled) texts[i].enabled = false;
            pen.End();
        }

        static int CountLines(string s)
        {
            int n = 0;
            foreach (char ch in s) if (ch == '\n') n++;
            return n;
        }

        public Text Text(Vector2 pos, string s, int size, Color c, TextAnchor anchor = TextAnchor.MiddleCenter, float width = 400f, FontStyle style = FontStyle.Normal)
        {
            Text t;
            if (used < texts.Count) t = texts[used];
            else
            {
                var go = new GameObject("T", typeof(RectTransform), typeof(CanvasRenderer), typeof(Text), typeof(Outline));
                go.layer = root.gameObject.layer;
                go.transform.SetParent(root, false);
                t = go.GetComponent<Text>();
                t.font = font;
                t.material = overlay;
                t.supportRichText = true;
                t.raycastTarget = false;
                t.horizontalOverflow = HorizontalWrapMode.Overflow;
                t.verticalOverflow = VerticalWrapMode.Overflow;
                var o = go.GetComponent<Outline>();
                o.effectColor = new Color(0f, 0f, 0f, 0.55f);   // Godot text outline (translucent black)
                o.effectDistance = new Vector2(1.6f, -1.6f);
                OnGraphicCreated(t);
                texts.Add(t);
            }
            used++;
            t.enabled = true;
            t.text = s;
            t.fontSize = Mathf.Max(size, 4);
            t.fontStyle = style;
            t.lineSpacing = 1f;
            t.color = c;
            t.alignment = anchor;
            var rt = t.rectTransform;
            rt.sizeDelta = new Vector2(width, size * 1.4f * (1 + CountLines(s)));
            // place the box according to the anchor (pos = the reference point for that alignment)
            Vector2 piv = anchor switch
            {
                TextAnchor.UpperLeft => new Vector2(0f, 1f), TextAnchor.UpperCenter => new Vector2(0.5f, 1f), TextAnchor.UpperRight => new Vector2(1f, 1f),
                TextAnchor.MiddleLeft => new Vector2(0f, 0.5f), TextAnchor.MiddleRight => new Vector2(1f, 0.5f),
                TextAnchor.LowerLeft => new Vector2(0f, 0f), TextAnchor.LowerCenter => new Vector2(0.5f, 0f), TextAnchor.LowerRight => new Vector2(1f, 0f),
                _ => new Vector2(0.5f, 0.5f),
            };
            rt.pivot = piv;
            rt.anchoredPosition = pos;
            return t;
        }

        /// <summary>Cleans up every object using that layer (tests · rebuild).</summary>
        public virtual void Destroy()
        {
            if (root != null) Object.Destroy(root.gameObject);
            if (overlay != null) Object.Destroy(overlay);
        }
    }
}
