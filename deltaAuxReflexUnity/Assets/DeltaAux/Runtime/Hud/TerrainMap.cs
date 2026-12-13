using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace DeltaAux.Hud
{
    /// <summary>
    /// 전체 지형 지도의 좌표 틀 — 씬의 모든 Terrain을 합친 수평 범위 (북쪽 위: +Z = 위, +X = 오른쪽).
    /// 기준 Terrain(Anchor)에 상대적으로 저장 → Floating Origin이 월드를 옮겨도 (지형 · 기체가 같이 움직임) 지도 위치가 그대로.
    /// </summary>
    public sealed class TerrainMapLayout
    {
        public Transform Anchor { get; private set; }
        /// <summary>굽던 때 기준의 수평 최솟값 (x, z) · 크기 (m).</summary>
        public Vector2 Min { get; private set; }
        public Vector2 Size { get; private set; }
        Vector3 anchorAtBake;

        /// <summary>지금 월드에서 지도 원점 이동량 (Floating Origin 등으로 기준 Terrain이 옮겨진 만큼).</summary>
        Vector2 Drift
        {
            get
            {
                if (Anchor == null) return Vector2.zero;
                Vector3 d = Anchor.position - anchorAtBake;
                return new Vector2(d.x, d.z);
            }
        }

        public static TerrainMapLayout From(IList<Terrain> terrains)
        {
            if (terrains == null || terrains.Count == 0) return null;
            Vector2 lo = new Vector2(float.PositiveInfinity, float.PositiveInfinity), hi = -lo;
            foreach (var t in terrains)
            {
                Vector3 p = t.GetPosition(), s = t.terrainData.size;
                lo = Vector2.Min(lo, new Vector2(p.x, p.z));
                hi = Vector2.Max(hi, new Vector2(p.x + s.x, p.z + s.z));
            }
            var anchor = terrains[0].transform;
            return new TerrainMapLayout
            {
                Anchor = anchor,
                anchorAtBake = anchor.position,
                Min = lo,
                Size = Vector2.Max(hi - lo, Vector2.one),
            };
        }

        /// <summary>월드 위치 → 지도 UV (0..1, (0,0) = 남서쪽 끝, (1,1) = 북동쪽 끝). 범위 밖이면 0..1을 벗어남.</summary>
        public Vector2 ToUv(Vector3 world)
        {
            Vector2 o = Min + Drift;
            return new Vector2((world.x - o.x) / Size.x, (world.z - o.y) / Size.y);
        }

        /// <summary>UV → 지금 월드 수평 위치 (x, z).</summary>
        public Vector2 ToWorldXZ(Vector2 uv) => Min + Drift + Vector2.Scale(uv, Size);
    }

    /// <summary>
    /// 전체 지형 지도 굽기 — 높이 샘플(Terrain.SampleHeight) → 고도 색 + 음영(북서쪽 빛) + 등고선 → Texture2D (북쪽 위).
    /// 지형 밖은 투명. 여러 프레임에 나눠 샘플 (시작할 때 끊김 없게).
    /// </summary>
    public static class TerrainMapBaker
    {
        static readonly Color Low = new Color(0.04f, 0.13f, 0.16f), Mid = new Color(0.12f, 0.34f, 0.36f), High = new Color(0.62f, 0.80f, 0.76f);
        static readonly Color ContourC = new Color(0.55f, 0.95f, 1f);

        /// <summary>씬(비우면 활성 씬)의 켜진 Terrain 전부 (지형 데이터 있는 것만).</summary>
        public static Terrain[] FindTerrains(Scene scene = default)
        {
            var all = UnityEngine.Object.FindObjectsByType<Terrain>(FindObjectsSortMode.None);
            var list = new List<Terrain>();
            foreach (var t in all)
                if (t != null && t.isActiveAndEnabled && t.terrainData != null && (!scene.IsValid() || t.gameObject.scene == scene))
                    list.Add(t);
            list.Sort((a, b) => string.CompareOrdinal(a.name, b.name));   // 기준 Terrain이 매번 같게
            return list.ToArray();
        }

        /// <summary>긴 변 = resolution 픽셀, 짧은 변은 비율대로.</summary>
        public static Vector2Int TextureSize(TerrainMapLayout layout, int resolution)
        {
            resolution = Mathf.Clamp(resolution, 16, 4096);
            float a = layout.Size.x / layout.Size.y;
            return a >= 1f
                ? new Vector2Int(resolution, Mathf.Max(2, Mathf.RoundToInt(resolution / a)))
                : new Vector2Int(Mathf.Max(2, Mathf.RoundToInt(resolution * a)), resolution);
        }

        /// <summary>등고선 간격 자동: 높이 차의 약 1/12을 1 · 2 · 5 × 10ⁿ m로.</summary>
        public static float AutoContour(float heightRange)
        {
            float raw = Mathf.Max(heightRange / 12f, 1f);
            float p = Mathf.Pow(10f, Mathf.Floor(Mathf.Log10(raw)));
            float n = raw / p;
            return (n < 1.5f ? 1f : n < 3.5f ? 2f : n < 7.5f ? 5f : 10f) * p;
        }

        /// <summary>
        /// 지도 굽기 (코루틴). rowsPerFrame 줄씩 샘플 → 다 되면 done(텍스처, 최저 · 최고 높이).
        /// contourInterval ≤ 0이면 자동.
        /// </summary>
        public static IEnumerator Bake(TerrainMapLayout layout, IList<Terrain> terrains, int resolution, float contourInterval,
                                       Action<Texture2D> done, int rowsPerFrame = 24)
        {
            var size = TextureSize(layout, resolution);
            int w = size.x, h = size.y;
            var heights = new float[w * h];
            float lo = float.PositiveInfinity, hi = float.NegativeInfinity;
            Vector2 step = new Vector2(layout.Size.x / w, layout.Size.y / h);
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    Vector2 xz = layout.ToWorldXZ(new Vector2((x + 0.5f) / w, (y + 0.5f) / h));
                    float v = Sample(terrains, xz);
                    heights[y * w + x] = v;
                    if (!float.IsNaN(v))
                    {
                        lo = Mathf.Min(lo, v);
                        hi = Mathf.Max(hi, v);
                    }
                }
                if (rowsPerFrame > 0 && (y + 1) % rowsPerFrame == 0) yield return null;
            }
            done?.Invoke(Colorize(heights, w, h, lo, hi, step, contourInterval));
        }

        /// <summary>그 수평 위치의 지면 높이 (월드 y), 어느 Terrain에도 없으면 NaN.</summary>
        public static float Sample(IList<Terrain> terrains, Vector2 xz)
        {
            foreach (var t in terrains)
            {
                if (t == null) continue;
                Vector3 p = t.GetPosition(), s = t.terrainData.size;
                if (xz.x < p.x || xz.y < p.z || xz.x > p.x + s.x || xz.y > p.z + s.z) continue;
                return t.SampleHeight(new Vector3(xz.x, 0f, xz.y)) + p.y;
            }
            return float.NaN;
        }

        /// <summary>높이 배열 → 지도 색 (고도 색 × 음영 + 등고선, 5번째마다 굵게 밝게).</summary>
        public static Texture2D Colorize(float[] heights, int w, int h, float lo, float hi, Vector2 stepMeters, float contourInterval)
        {
            if (float.IsInfinity(lo)) { lo = 0f; hi = 1f; }
            float range = Mathf.Max(hi - lo, 1f);
            float ci = contourInterval > 0f ? contourInterval : AutoContour(range);
            Vector3 light = new Vector3(-1f, 1.4f, 1f).normalized;   // 북서쪽 위에서 (x = 동, y = 위, z = 북)
            var px = new Color32[w * h];
            float H(int x, int y)
            {
                x = Mathf.Clamp(x, 0, w - 1);
                y = Mathf.Clamp(y, 0, h - 1);
                return heights[y * w + x];
            }
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    float v = heights[y * w + x];
                    if (float.IsNaN(v))
                    {
                        px[y * w + x] = new Color32(0, 0, 0, 0);
                        continue;
                    }
                    float l = H(x - 1, y), r = H(x + 1, y), d = H(x, y - 1), u = H(x, y + 1);
                    if (float.IsNaN(l)) l = v;
                    if (float.IsNaN(r)) r = v;
                    if (float.IsNaN(d)) d = v;
                    if (float.IsNaN(u)) u = v;
                    Vector3 n = new Vector3(-(r - l) / (2f * stepMeters.x), 1f, -(u - d) / (2f * stepMeters.y)).normalized;
                    float shade = 0.45f + 0.75f * Mathf.Max(Vector3.Dot(n, light), 0f);

                    float t = Mathf.Clamp01((v - lo) / range);
                    Color c = t < 0.5f ? Color.Lerp(Low, Mid, t * 2f) : Color.Lerp(Mid, High, (t - 0.5f) * 2f);
                    c *= shade;

                    // 등고선: 오른쪽 · 위쪽 이웃과 등고선 칸이 다르면 선
                    int band = Mathf.FloorToInt(v / ci);
                    bool line = Mathf.FloorToInt(r / ci) != band || Mathf.FloorToInt(u / ci) != band;
                    if (line)
                    {
                        int top = Mathf.Max(band, Mathf.Max(Mathf.FloorToInt(r / ci), Mathf.FloorToInt(u / ci)));
                        bool major = top % 5 == 0;
                        c = Color.Lerp(c, ContourC, major ? 0.55f : 0.25f);
                    }
                    c.a = 0.92f;
                    px[y * w + x] = c;
                }
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false)
            {
                name = "TerrainMap",
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                hideFlags = HideFlags.DontSave,
            };
            tex.SetPixels32(px);
            tex.Apply(false, false);   // 읽기 가능하게 둠 (테스트 · 디버그)
            return tex;
        }
    }
}
