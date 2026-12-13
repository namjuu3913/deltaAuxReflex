using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace DeltaAux.Hud
{
    /// <summary>
    /// 모니터 구면 UI용 메시 쪼개기 — 큰 삼각형(배경 · 게이지 · 긴 선)을 잘게 나눠 MonitorUI 셰이더가 구면으로 휠 때
    /// 곡면이 매끈하게 (정점 4개짜리 사각형은 휘어도 직선 현이 됨). 글자처럼 작은 조각은 그대로.
    /// 모양은 바꾸지 않고(평면 위에서 나누기만) 휘는 건 셰이더가 한다. MonitorUiCanvas가 캔버스 안 Graphic에 자동으로 붙인다.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class MonitorCurveMesh : BaseMeshEffect
    {
        [Tooltip("조각 최대 크기 (°, 구면 기준)")]
        [Range(0.5f, 10f)] public float segmentDeg = 2f;
        [Tooltip("UI 구 반경 (m) — 조각 크기 계산용")]
        public float radius = 3.4f;

        static readonly List<UIVertex> src = new List<UIVertex>(), dst = new List<UIVertex>();

        public override void ModifyMesh(VertexHelper vh)
        {
            if (!IsActive() || vh.currentVertCount == 0) return;
            float scale = Mathf.Abs(transform.lossyScale.x);
            if (scale < 1e-7f) return;
            float rad = radius;   // 캔버스가 다른 거리로 옮겨지면(깊이 있는 마커) 그 거리 기준
            var cv = graphic != null ? graphic.canvas : null;
            var ui = cv != null ? cv.GetComponent<MonitorUiCanvas>() : null;
            if (ui != null) rad = ui.radius;
            float maxLen = rad * segmentDeg * Mathf.Deg2Rad / scale;   // 로컬 단위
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
                // 무게중심 격자: (i, j) → a + (b - a)·i/n + (c - a)·j/n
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
