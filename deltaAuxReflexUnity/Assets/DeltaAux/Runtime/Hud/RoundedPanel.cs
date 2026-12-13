using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace DeltaAux.Hud
{
    /// <summary>
    /// 모서리가 둥근 사각형 · 원 Image (랩 콘솔 패널 바탕 · 테두리). 스프라이트는 코드로 만들어 공유한다
    /// (에셋 없음 — 씬에는 저장되지 않고 켜질 때마다 다시 붙음).
    ///   RoundedRect: 9-slice, cornerRadius = 캔버스 단위 모서리 반경 (rect 크기를 바꿔도 모서리 유지)
    ///   Circle:      Simple, rect에 꽉 차는 원
    ///   border:      속이 빈 테두리만 (같은 rect에 fill과 겹쳐 씀)
    /// </summary>
    [ExecuteAlways]
    [DisallowMultipleComponent]
    [RequireComponent(typeof(Image))]
    public sealed class RoundedPanel : MonoBehaviour
    {
        public enum Shape { RoundedRect, Circle }

        public Shape shape = Shape.RoundedRect;
        [Tooltip("테두리만 그림 (끄면 꽉 찬 바탕)")]
        public bool border;
        [Tooltip("모서리 반경 (캔버스 단위, RoundedRect만)")]
        [Min(1f)] public float cornerRadius = 44f;

        const int RectR = 32, RectBorderPx = RectR + 2, RectSize = RectBorderPx * 2 + 2, CircleSize = 256;
        const float RectStroke = 3f, CircleStroke = 4f;
        static readonly Dictionary<int, Sprite> cache = new Dictionary<int, Sprite>();
        bool dirty;

        void OnEnable() => Refresh();

        void OnValidate() => dirty = true;   // OnValidate 안에서 Graphic을 고치면 경고 → 다음 Update에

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
                // 모서리 단위 = border px / multiplier (스프라이트 ppu 100 = 캔버스 기준 100)
                float m = RectBorderPx / Mathf.Max(cornerRadius, 1f);
                if (!Mathf.Approximately(img.pixelsPerUnitMultiplier, m)) img.pixelsPerUnitMultiplier = m;
            }
            else if (img.type != Image.Type.Simple) img.type = Image.Type.Simple;
            img.fillCenter = true;
        }

        /// <summary>공유 스프라이트 (모양 × 테두리 여부마다 하나).</summary>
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

        /// <summary>부호 거리 d (안쪽 음수) → 알파. stroke &gt; 0이면 가장자리 띠만.</summary>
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
