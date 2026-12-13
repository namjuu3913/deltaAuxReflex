using System.Collections;
using System.Collections.Generic;
using DeltaAux.Hud;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace DeltaAux.Tests
{
    /// <summary>Lap console full terrain map: extent (union of all Terrains) · north-up coordinates · same spot after world shifts · baking (transparent outside terrain).</summary>
    public sealed class TerrainMapTests
    {
        readonly List<Object> trash = new List<Object>();

        [TearDown]
        public void TearDown()
        {
            foreach (var o in trash) if (o != null) Object.Destroy(o);
            trash.Clear();
        }

        Terrain MakeTerrain(Vector3 pos, float size, float heightScale, bool slopeNorth)
        {
            var td = new TerrainData { heightmapResolution = 33 };
            td.size = new Vector3(size, heightScale, size);
            var h = new float[33, 33];
            for (int y = 0; y < 33; y++)
                for (int x = 0; x < 33; x++)
                    h[y, x] = slopeNorth ? y / 32f : 0.25f;   // [z, x]
            td.SetHeights(0, 0, h);
            var go = Terrain.CreateTerrainGameObject(td);
            go.transform.position = pos;
            trash.Add(go);
            trash.Add(td);
            return go.GetComponent<Terrain>();
        }

        [UnityTest]
        public IEnumerator Layout_UnionOfTerrains_NorthUp_FollowsWorldShift()
        {
            var a = MakeTerrain(new Vector3(-1000f, 0f, -1000f), 1000f, 100f, false);
            var b = MakeTerrain(new Vector3(0f, 0f, 0f), 1000f, 100f, false);
            yield return null;
            var layout = TerrainMapLayout.From(new[] { a, b });
            Assert.AreEqual(new Vector2(-1000f, -1000f), layout.Min);
            Assert.AreEqual(new Vector2(2000f, 2000f), layout.Size);
            Assert.AreEqual(new Vector2(0f, 0f), layout.ToUv(new Vector3(-1000f, 50f, -1000f)), "southwest corner = (0,0)");
            Assert.AreEqual(new Vector2(0.5f, 1f), layout.ToUv(new Vector3(0f, 0f, 1000f)), "north = up (v = 1)");
            Assert.AreEqual(new Vector2(1f, 0.5f), layout.ToUv(new Vector3(1000f, 0f, 0f)), "east = right");

            // even if the whole world moves like Floating Origin, the same terrain point keeps the same UV
            Vector3 shift = new Vector3(1500f, 0f, -700f);
            a.transform.position += shift;
            b.transform.position += shift;
            Assert.AreEqual(0.25f, layout.ToUv(new Vector3(-500f, 0f, 0f) + shift).x, 1e-4f);
            Assert.AreEqual(0.5f, layout.ToUv(new Vector3(-500f, 0f, 0f) + shift).y, 1e-4f);
        }

        [UnityTest]
        public IEnumerator Bake_AspectFromBounds_TransparentOutsideTerrain_BrighterUphill()
        {
            // two diagonal tiles (southwest · northeast) → the northwest · southeast tiles have no terrain; the northeast tile slopes up to the north
            var sw = MakeTerrain(new Vector3(0f, 0f, 0f), 1000f, 400f, false);
            var ne = MakeTerrain(new Vector3(1000f, 0f, 1000f), 1000f, 400f, true);
            yield return null;
            var terrains = new[] { sw, ne };
            var layout = TerrainMapLayout.From(terrains);
            Texture2D tex = null;
            var it = TerrainMapBaker.Bake(layout, terrains, 64, 100000f, t => tex = t, rowsPerFrame: 0);   // no contours (for color comparison)
            while (it.MoveNext()) { }
            Assert.IsNotNull(tex);
            trash.Add(tex);
            Assert.AreEqual(64, tex.width);
            Assert.AreEqual(64, tex.height, "square extent → square map");
            Assert.Less(tex.GetPixel(10, 54).a, 0.01f, "northwest tile = no terrain → transparent");
            Assert.Less(tex.GetPixel(54, 10).a, 0.01f, "southeast tile = transparent");
            Assert.Greater(tex.GetPixel(10, 10).a, 0.5f, "southwest tile = terrain");
            // northeast tile: north (high) is brighter than south (low) (height color)
            Color low = tex.GetPixel(48, 36), high = tex.GetPixel(48, 61);
            Assert.Greater(high.grayscale, low.grayscale, "higher is brighter");
        }

        [Test]
        public void AutoContour_NiceSteps()
        {
            Assert.AreEqual(100f, TerrainMapBaker.AutoContour(1200f));
            Assert.AreEqual(20f, TerrainMapBaker.AutoContour(300f));
            Assert.AreEqual(500f, TerrainMapBaker.AutoContour(6000f));
            Assert.AreEqual(1f, TerrainMapBaker.AutoContour(3f), "minimum 1 m");
        }

        [Test]
        public void TextureSize_KeepsAspect()
        {
            var t = MakeTerrain(Vector3.zero, 1000f, 10f, false);
            var u = MakeTerrain(new Vector3(1000f, 0f, 0f), 1000f, 10f, false);
            var layout = TerrainMapLayout.From(new[] { t, u });
            Assert.AreEqual(new Vector2Int(512, 256), TerrainMapBaker.TextureSize(layout, 512), "width 2 : height 1");
        }
    }
}
