using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace DeltaAux.Hud
{
    /// <summary>
    /// Mesh subdivision for spherical monitor UI — splits large triangles (backgrounds · gauges · long lines) so the curve stays smooth
    /// when the MonitorUI shader bends them onto the sphere (a 4-vertex quad stays a straight chord when bent). Small pieces like glyphs are left alone.
    /// The shape is unchanged (only split on the plane); the shader does the bending. MonitorUiCanvas attaches it automatically to Graphics in its canvas.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class MonitorCurveMesh : BaseMeshEffect
    {
        [Tooltip("Max piece size (°, on the sphere)")]
        [Range(0.5f, 10f)] public float segmentDeg = 2f;
        [Tooltip("UI sphere radius (m) — for piece size")]
        public float radius = 3.4f;

        static readonly List<UIVertex> src = new List<UIVertex>(), dst = new List<UIVertex>();

        public override void ModifyMesh(VertexHelper vh)
        {
            if (!IsActive() || vh.currentVertCount == 0) return;
            float scale = Mathf.Abs(transform.lossyScale.x);
            if (scale < 1e-7f) return;
            float rad = radius;   // if the canvas moves to another distance (depth markers), use that distance
            var cv = graphic != null ? graphic.canvas : null;
            var ui = cv != null ? cv.GetComponent<MonitorUiCanvas>() : null;
            if (ui != null) rad = ui.radius;
            float maxLen = rad * segmentDeg * Mathf.Deg2Rad / scale;   // local units
            float max2 = maxLen * maxLen;

            src.Clear();
            vh.GetUIVertexStream(src);
            bool need = false;
            for (int i = 0; i + 2 < src.Count && !need; i += 3)
                need = MaxEdge2(src[i].position, src[i + 1].position, src[i + 2].position) > max2;
            if (!need) return;

            dst.Clear();
            for (int i = 0; i + 2 < src.Count; i += 3)
            {
                UIVertex a = src[i], b = src[i + 1], c = src[i + 2];
                int n = Mathf.Clamp(Mathf.CeilToInt(Mathf.Sqrt(MaxEdge2(a.position, b.position, c.position)) / maxLen), 1, 64);
                if (n == 1) { dst.Add(a); dst.Add(b); dst.Add(c); continue; }
                // barycentric grid: (i, j) → a + (b - a)·i/n + (c - a)·j/n
                for (int r = 0; r < n; r++)
                    for (int q = 0; q < n - r; q++)
                    {
                        dst.Add(At(a, b, c, r, q, n));
                        dst.Add(At(a, b, c, r + 1, q, n));
                        dst.Add(At(a, b, c, r, q + 1, n));
                        if (q < n - r - 1)
                        {
                            dst.Add(At(a, b, c, r + 1, q, n));
                            dst.Add(At(a, b, c, r + 1, q + 1, n));
                            dst.Add(At(a, b, c, r, q + 1, n));
                        }
                    }
            }
            vh.Clear();
            vh.AddUIVertexTriangleStream(dst);
        }

        static float MaxEdge2(Vector3 a, Vector3 b, Vector3 c) =>
            Mathf.Max((b - a).sqrMagnitude, Mathf.Max((c - b).sqrMagnitude, (a - c).sqrMagnitude));

        static UIVertex At(UIVertex a, UIVertex b, UIVertex c, int i, int j, int n)
        {
            float u = (float)i / n, v = (float)j / n, w = 1f - u - v;
            return new UIVertex
            {
                position = a.position * w + b.position * u + c.position * v,
                normal = a.normal * w + b.normal * u + c.normal * v,
                tangent = a.tangent * w + b.tangent * u + c.tangent * v,
                color = Lerp3(a.color, b.color, c.color, w, u, v),
                uv0 = a.uv0 * w + b.uv0 * u + c.uv0 * v,
                uv1 = a.uv1 * w + b.uv1 * u + c.uv1 * v,
                uv2 = a.uv2 * w + b.uv2 * u + c.uv2 * v,
                uv3 = a.uv3 * w + b.uv3 * u + c.uv3 * v,
            };
        }

        static Color32 Lerp3(Color32 a, Color32 b, Color32 c, float w, float u, float v) => new Color32(
            (byte)Mathf.Clamp(Mathf.RoundToInt(a.r * w + b.r * u + c.r * v), 0, 255),
            (byte)Mathf.Clamp(Mathf.RoundToInt(a.g * w + b.g * u + c.g * v), 0, 255),
            (byte)Mathf.Clamp(Mathf.RoundToInt(a.b * w + b.b * u + c.b * v), 0, 255),
            (byte)Mathf.Clamp(Mathf.RoundToInt(a.a * w + b.a * u + c.a * v), 0, 255));
    }
}
