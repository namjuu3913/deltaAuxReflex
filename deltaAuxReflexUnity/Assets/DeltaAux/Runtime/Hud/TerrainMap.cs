using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace DeltaAux.Hud
{
    /// <summary>
    /// Coordinate frame of the full terrain map — the horizontal extent of all Terrains in the scene (north up: +Z = up, +X = right).
    /// Stored relative to a reference Terrain (Anchor) → the map position stays the same when Floating Origin shifts the world (terrain · ship move together).
    /// </summary>
    public sealed class TerrainMapLayout
    {
        public Transform Anchor { get; private set; }
        /// <summary>Horizontal minimum (x, z) · size (m) at bake time.</summary>
        public Vector2 Min { get; private set; }
        public Vector2 Size { get; private set; }
        Vector3 anchorAtBake;

        /// <summary>Map origin offset in the current world (how far the reference Terrain moved, e.g. by Floating Origin).</summary>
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

        /// <summary>World position → map UV (0..1, (0,0) = southwest corner, (1,1) = northeast corner). Outside 0..1 if out of range.</summary>
        public Vector2 ToUv(Vector3 world)
        {
            Vector2 o = Min + Drift;
            return new Vector2((world.x - o.x) / Size.x, (world.z - o.y) / Size.y);
        }

        /// <summary>UV → current world horizontal position (x, z).</summary>
        public Vector2 ToWorldXZ(Vector2 uv) => Min + Drift + Vector2.Scale(uv, Size);
    }

    /// <summary>
    /// Bakes the full terrain map — height samples (Terrain.SampleHeight) → height color + shading (northwest light) + contours → Texture2D (north up).
    /// Transparent outside the terrain. Sampling is spread over frames (no hitch at start).
    /// </summary>
    public static class TerrainMapBaker
    {
        static readonly Color Low = new Color(0.04f, 0.13f, 0.16f), Mid = new Color(0.12f, 0.34f, 0.36f), High = new Color(0.62f, 0.80f, 0.76f);
        static readonly Color ContourC = new Color(0.55f, 0.95f, 1f);

        /// <summary>All enabled Terrains in the scene (active scene if empty), only those with terrain data.</summary>
        public static Terrain[] FindTerrains(Scene scene = default)
        {
            var all = UnityEngine.Object.FindObjectsByType<Terrain>(FindObjectsSortMode.None);
            var list = new List<Terrain>();
            foreach (var t in all)
                if (t != null && t.isActiveAndEnabled && t.terrainData != null && (!scene.IsValid() || t.gameObject.scene == scene))
                    list.Add(t);
            list.Sort((a, b) => string.CompareOrdinal(a.name, b.name));   // so the reference Terrain is the same every time
            return list.ToArray();
        }

        /// <summary>Long side = resolution pixels, short side by aspect ratio.</summary>
        public static Vector2Int TextureSize(TerrainMapLayout layout, int resolution)
        {
            resolution = Mathf.Clamp(resolution, 16, 4096);
            float a = layout.Size.x / layout.Size.y;
            return a >= 1f
                ? new Vector2Int(resolution, Mathf.Max(2, Mathf.RoundToInt(resolution / a)))
                : new Vector2Int(Mathf.Max(2, Mathf.RoundToInt(resolution * a)), resolution);
        }

        /// <summary>Automatic contour interval: about 1/12 of the height range, rounded to 1 · 2 · 5 × 10ⁿ m.</summary>
        public static float AutoContour(float heightRange)
        {
            float raw = Mathf.Max(heightRange / 12f, 1f);
            float p = Mathf.Pow(10f, Mathf.Floor(Mathf.Log10(raw)));
            float n = raw / p;
            return (n < 1.5f ? 1f : n < 3.5f ? 2f : n < 7.5f ? 5f : 10f) * p;
        }

        /// <summary>
        /// Map bake (coroutine). Samples rowsPerFrame rows at a time → when finished, done(texture, min · max height).
        /// contourInterval ≤ 0 means automatic.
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

        /// <summary>Ground height at that horizontal position (world y), NaN if on no Terrain.</summary>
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

        /// <summary>Height array → map colors (height color × shading + contours, every 5th thicker and brighter).</summary>
        public static Texture2D Colorize(float[] heights, int w, int h, float lo, float hi, Vector2 stepMeters, float contourInterval)
        {
            if (float.IsInfinity(lo)) { lo = 0f; hi = 1f; }
            float range = Mathf.Max(hi - lo, 1f);
            float ci = contourInterval > 0f ? contourInterval : AutoContour(range);
            Vector3 light = new Vector3(-1f, 1.4f, 1f).normalized;   // from above the northwest (x = east, y = up, z = north)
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

                    // contours: a line where the contour band differs from the right · upper neighbor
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
            tex.Apply(false, false);   // kept readable (tests · debug)
            return tex;
        }
    }
}
