using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace DeltaAux.Hud
{
    /// <summary>
    /// HUD 벡터 펜 — Godot hud/hud_pen.gd의 2패스 방식 그대로.
    ///   FILL    반투명 채움 (가장 아래)
    ///   OUTLINE 모든 선 · 점의 검은 외곽선 (코어 + outlineExtra)
    ///   CORE    밝은 선 — 외곽선을 다 그린 뒤라 교차점에서 밝은 선이 잘리지 않음
    /// 매 프레임 Begin() → 그리기 → End(). 좌표는 HUD 캔버스 단위(y 위가 +).
    /// 외곽선 두께는 그릴 때의 OutlineExtra 값을 요소마다 기억한다 (마커는 1.5, 계기는 3).
    /// </summary>
    [RequireComponent(typeof(CanvasRenderer))]
    public sealed class HudPen : MaskableGraphic
    {
        /// <summary>Godot HudPen.OUTLINE_COLOR (밤 배경 → 은은한 외곽선).</summary>
        public Color outlineColor = new Color(0f, 0f, 0f, 0.45f);

        /// <summary>지금부터 그리는 요소의 외곽선 추가 두께.</summary>
        public float OutlineExtra { get; set; } = 3f;

        struct Seg { public Vector2 a, b; public float w, ox; public Color c; public bool outline, round; }
        struct Fill { public Vector2[] pts; public Color c; }
        struct DotP { public Vector2 p; public float r, ox; public Color c; }

        readonly List<Seg> segs = new List<Seg>(4096);
        readonly List<Fill> fills = new List<Fill>(128);
        readonly List<DotP> dots = new List<DotP>(256);

        public void Begin()
        {
            segs.Clear();
            fills.Clear();
            dots.Clear();
        }

        public void End() => SetVerticesDirty();

        public void Line(Vector2 a, Vector2 b, Color c, float w = 2f, bool outlined = true, bool round = false)
            => segs.Add(new Seg { a = a, b = b, w = w, ox = OutlineExtra, c = c, outline = outlined, round = round });

        /// <summary>둥근 끝 막대. outlined = false면 코어만 (막대 안 밝은 심).</summary>
        public void Capsule(Vector2 a, Vector2 b, Color c, float w, bool outlined = true) => Line(a, b, c, w, outlined, true);

        public void Polyline(IList<Vector2> p, Color c, float w = 2f, bool closed = false)
        {
            for (int i = 0; i + 1 < p.Count; i++) Line(p[i], p[i + 1], c, w);
            if (closed && p.Count > 2) Line(p[p.Count - 1], p[0], c, w);
        }

        public void Closed(IList<Vector2> p, Color c, float w = 2f) => Polyline(p, c, w, true);

        public void Dashed(Vector2 a, Vector2 b, Color c, float w, float dash)
        {
            float len = Vector2.Distance(a, b);
            if (len < 0.01f) return;
            Vector2 d = (b - a) / len;
            for (float t = 0f; t < len; t += dash * 2f) Line(a + d * t, a + d * Mathf.Min(t + dash, len), c, w);
        }

        public void Arc(Vector2 center, float r, Color c, float w = 2f, float from = 0f, float to = Mathf.PI * 2f, int seg = 64)
        {
            int n = Mathf.Max(2, Mathf.CeilToInt(seg * Mathf.Abs(to - from) / (Mathf.PI * 2f)));
            Vector2 prev = center + new Vector2(Mathf.Cos(from), Mathf.Sin(from)) * r;
            for (int i = 1; i <= n; i++)
            {
                float a = Mathf.Lerp(from, to, (float)i / n);
                Vector2 p = center + new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * r;
                Line(prev, p, c, w);
                prev = p;
            }
        }

        /// <summary>채운 점 (외곽선 포함).</summary>
        public void Dot(Vector2 p, float r, Color c) => dots.Add(new DotP { p = p, r = r, c = c, ox = OutlineExtra });

        /// <summary>볼록 다각형 반투명 채움 (FILL 패스).</summary>
        public void FillPoly(IList<Vector2> pts, Color c)
        {
            var a = new Vector2[pts.Count];
            pts.CopyTo(a, 0);
            fills.Add(new Fill { pts = a, c = c });
        }

        public void FillRect(Vector2 min, Vector2 max, Color c)
            => FillPoly(new[] { min, new Vector2(max.x, min.y), max, new Vector2(min.x, max.y) }, c);

        // ── 메시: FILL → OUTLINE → CORE ──
        protected override void OnPopulateMesh(VertexHelper vh)
        {
            vh.Clear();
            foreach (var f in fills)
            {
                int start = vh.currentVertCount;
                foreach (var p in f.pts) vh.AddVert(p, f.c, Vector4.zero);
                for (int i = 1; i + 1 < f.pts.Length; i++) vh.AddTriangle(start, start + i, start + i + 1);
            }
            foreach (var s in segs)
            {
                if (!s.outline) continue;
                var oc = OutlineOf(s.c);
                Quad(vh, s.a, s.b, s.w + s.ox, oc, s.round ? 0f : s.ox * 0.5f);
                if (s.round) { Disc(vh, s.a, (s.w + s.ox) * 0.5f, oc); Disc(vh, s.b, (s.w + s.ox) * 0.5f, oc); }
            }
            foreach (var d in dots) Disc(vh, d.p, d.r + d.ox * 0.5f, OutlineOf(d.c));
            foreach (var s in segs)
            {
                Quad(vh, s.a, s.b, s.w, s.c, 0f);
                if (s.round) { Disc(vh, s.a, s.w * 0.5f, s.c); Disc(vh, s.b, s.w * 0.5f, s.c); }
            }
            foreach (var d in dots) Disc(vh, d.p, d.r, d.c);
        }

        Color OutlineOf(Color c) => new Color(outlineColor.r, outlineColor.g, outlineColor.b, outlineColor.a * c.a);

        static void Quad(VertexHelper vh, Vector2 a, Vector2 b, float w, Color c, float extend)
        {
            Vector2 d = b - a;
            float len = d.magnitude;
            if (len < 1e-4f) return;
            d /= len;
            Vector2 n = new Vector2(-d.y, d.x) * (w * 0.5f);
            a -= d * extend;
            b += d * extend;
            int i = vh.currentVertCount;
            vh.AddVert(a - n, c, Vector4.zero);
            vh.AddVert(a + n, c, Vector4.zero);
            vh.AddVert(b + n, c, Vector4.zero);
            vh.AddVert(b - n, c, Vector4.zero);
            vh.AddTriangle(i, i + 1, i + 2);
            vh.AddTriangle(i, i + 2, i + 3);
        }

        static void Disc(VertexHelper vh, Vector2 p, float r, Color c, int seg = 12)
        {
            int center = vh.currentVertCount;
            vh.AddVert(p, c, Vector4.zero);
            for (int i = 0; i <= seg; i++)
            {
                float a = Mathf.PI * 2f * i / seg;
                vh.AddVert(p + new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * r, c, Vector4.zero);
                if (i > 0) vh.AddTriangle(center, center + i, center + i + 1);
            }
        }
    }
}
