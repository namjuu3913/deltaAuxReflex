using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace DeltaAux.Hud
{
    /// <summary>
    /// Rounded-rectangle · circle Image (lap console panel background · border). Sprites are generated in code and shared
    /// (no assets — not saved in the scene, reattached whenever enabled).
    ///   RoundedRect: 9-slice, cornerRadius = corner radius in canvas units (corners stay the same when the rect resizes)
    ///   Circle:      Simple, a circle filling the rect
    ///   border:      hollow outline only (used on the same rect overlapping a fill)
    /// </summary>
    [ExecuteAlways]
    [DisallowMultipleComponent]
    [RequireComponent(typeof(Image))]
    public sealed class RoundedPanel : MonoBehaviour
    {
        public enum Shape { RoundedRect, Circle }

        public Shape shape = Shape.RoundedRect;
        [Tooltip("Draw the outline only (off = solid fill)")]
        public bool border;
        [Tooltip("Corner radius (canvas units, RoundedRect only)")]
        [Min(1f)] public float cornerRadius = 44f;

        const int RectR = 32, RectBorderPx = RectR + 2, RectSize = RectBorderPx * 2 + 2, CircleSize = 256;
        const float RectStroke = 3f, CircleStroke = 4f;
        static readonly Dictionary<int, Sprite> cache = new Dictionary<int, Sprite>();
        bool dirty;

        void OnEnable() => Refresh();

        void OnValidate() => dirty = true;   // modifying a Graphic inside OnValidate warns → do it in the next Update

        void Update()
        {
            if (!dirty) return;
            dirty = false;
            Refresh();
        }

        public void Refresh()
        {
            var img = GetComponent<Image>();
            if (img == null) return;
            var s = Get(shape, border);
            if (img.sprite != s) img.sprite = s;
            if (shape == Shape.RoundedRect)
            {
                if (img.type != Image.Type.Sliced) img.type = Image.Type.Sliced;
                // corner units = border px / multiplier (sprite ppu 100 = 100 canvas units)
                float m = RectBorderPx / Mathf.Max(cornerRadius, 1f);
                if (!Mathf.Approximately(img.pixelsPerUnitMultiplier, m)) img.pixelsPerUnitMultiplier = m;
            }
            else if (img.type != Image.Type.Simple) img.type = Image.Type.Simple;
            img.fillCenter = true;
        }

        /// <summary>Shared sprite (one per shape × border flag).</summary>
        public static Sprite Get(Shape shape, bool border)
        {
            int key = (int)shape * 2 + (border ? 1 : 0);
            if (cache.TryGetValue(key, out var s) && s != null) return s;
            s = shape == Shape.RoundedRect ? MakeRect(border) : MakeCircle(border);
            cache[key] = s;
            return s;
        }

        static Sprite MakeRect(bool border)
        {
            float half = RectSize * 0.5f, inner = half - RectR;
            var tex = NewTex(RectSize, border ? "RoundedRectBorder" : "RoundedRect");
            var px = new Color32[RectSize * RectSize];
            for (int y = 0; y < RectSize; y++)
                for (int x = 0; x < RectSize; x++)
                {
                    float qx = Mathf.Abs(x + 0.5f - half) - inner, qy = Mathf.Abs(y + 0.5f - half) - inner;
                    float d = new Vector2(Mathf.Max(qx, 0f), Mathf.Max(qy, 0f)).magnitude + Mathf.Min(Mathf.Max(qx, qy), 0f) - RectR;
                    px[y * RectSize + x] = new Color32(255, 255, 255, Alpha(d, border ? RectStroke : -1f));
                }
            tex.SetPixels32(px);
            tex.Apply(false, true);
            var sp = Sprite.Create(tex, new Rect(0, 0, RectSize, RectSize), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect,
                new Vector4(RectBorderPx, RectBorderPx, RectBorderPx, RectBorderPx));
            sp.name = tex.name;
            sp.hideFlags = HideFlags.HideAndDontSave;
            return sp;
        }

        static Sprite MakeCircle(bool border)
        {
            float half = CircleSize * 0.5f, r = half - 1f;
            var tex = NewTex(CircleSize, border ? "CircleBorder" : "Circle");
            var px = new Color32[CircleSize * CircleSize];
            for (int y = 0; y < CircleSize; y++)
                for (int x = 0; x < CircleSize; x++)
                {
                    float d = new Vector2(x + 0.5f - half, y + 0.5f - half).magnitude - r;
                    px[y * CircleSize + x] = new Color32(255, 255, 255, Alpha(d, border ? CircleStroke : -1f));
                }
            tex.SetPixels32(px);
            tex.Apply(false, true);
            var sp = Sprite.Create(tex, new Rect(0, 0, CircleSize, CircleSize), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect);
            sp.name = tex.name;
            sp.hideFlags = HideFlags.HideAndDontSave;
            return sp;
        }

        /// <summary>Signed distance d (negative inside) → alpha. If stroke &gt; 0, only the edge band.</summary>
        static byte Alpha(float d, float stroke)
        {
            float a = Mathf.Clamp01(0.5f - d);
            if (stroke > 0f) a *= Mathf.Clamp01(d + stroke + 0.5f);
            return (byte)Mathf.RoundToInt(a * 255f);
        }

        static Texture2D NewTex(int size, string name) => new Texture2D(size, size, TextureFormat.RGBA32, false)
        {
            name = name,
            wrapMode = TextureWrapMode.Clamp,
            filterMode = FilterMode.Bilinear,
            hideFlags = HideFlags.HideAndDontSave,
        };
    }
}
