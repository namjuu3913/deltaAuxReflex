using System.Collections;
using System.Collections.Generic;
using DeltaAux.Hud;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace DeltaAux.Tests
{
    /// <summary>랩 콘솔 전체 지형 지도: 범위(모든 Terrain 합) · 북쪽 위 좌표 · 월드 이동에도 같은 자리 · 굽기(지형 밖 투명).</summary>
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
            Assert.AreEqual(new Vector2(0f, 0f), layout.ToUv(new Vector3(-1000f, 50f, -1000f)), "남서쪽 끝 = (0,0)");
            Assert.AreEqual(new Vector2(0.5f, 1f), layout.ToUv(new Vector3(0f, 0f, 1000f)), "북쪽 = 위 (v = 1)");
            Assert.AreEqual(new Vector2(1f, 0.5f), layout.ToUv(new Vector3(1000f, 0f, 0f)), "동쪽 = 오른쪽");

            // Floating Origin처럼 월드 전체가 옮겨져도 같은 지형 지점은 같은 UV
            Vector3 shift = new Vector3(1500f, 0f, -700f);
            a.transform.position += shift;
            b.transform.position += shift;
            Assert.AreEqual(0.25f, layout.ToUv(new Vector3(-500f, 0f, 0f) + shift).x, 1e-4f);
            Assert.AreEqual(0.5f, layout.ToUv(new Vector3(-500f, 0f, 0f) + shift).y, 1e-4f);
        }

        [UnityTest]
        public IEnumerator Bake_AspectFromBounds_TransparentOutsideTerrain_BrighterUphill()
        {
            // 대각선 두 칸 (남서 · 북동) → 북서 · 남동 칸은 지형 없음, 북동 칸은 북쪽으로 오르막
            var sw = MakeTerrain(new Vector3(0f, 0f, 0f), 1000f, 400f, false);
            var ne = MakeTerrain(new Vector3(1000f, 0f, 1000f), 1000f, 400f, true);
            yield return null;
            var terrains = new[] { sw, ne };
            var layout = TerrainMapLayout.From(terrains);
            Texture2D tex = null;
            var it = TerrainMapBaker.Bake(layout, terrains, 64, 100000f, t => tex = t, rowsPerFrame: 0);   // 등고선 없이 (색 비교용)
            while (it.MoveNext()) { }
            Assert.IsNotNull(tex);
            trash.Add(tex);
            Assert.AreEqual(64, tex.width);
            Assert.AreEqual(64, tex.height, "정사각 범위 → 정사각 지도");
            Assert.Less(tex.GetPixel(10, 54).a, 0.01f, "북서 칸 = 지형 없음 → 투명");
            Assert.Less(tex.GetPixel(54, 10).a, 0.01f, "남동 칸 = 투명");
            Assert.Greater(tex.GetPixel(10, 10).a, 0.5f, "남서 칸 = 지형");
            // 북동 칸: 남쪽(낮음)보다 북쪽(높음)이 밝음 (고도 색)
            Color low = tex.GetPixel(48, 36), high = tex.GetPixel(48, 61);
            Assert.Greater(high.grayscale, low.grayscale, "높을수록 밝음");
        }

        [Test]
        public void AutoContour_NiceSteps()
        {
            Assert.AreEqual(100f, TerrainMapBaker.AutoContour(1200f));
            Assert.AreEqual(20f, TerrainMapBaker.AutoContour(300f));
            Assert.AreEqual(500f, TerrainMapBaker.AutoContour(6000f));
            Assert.AreEqual(1f, TerrainMapBaker.AutoContour(3f), "최소 1 m");
        }

        [Test]
        public void TextureSize_KeepsAspect()
        {
            var t = MakeTerrain(Vector3.zero, 1000f, 10f, false);
            var u = MakeTerrain(new Vector3(1000f, 0f, 0f), 1000f, 10f, false);
            var layout = TerrainMapLayout.From(new[] { t, u });
            Assert.AreEqual(new Vector2Int(512, 256), TerrainMapBaker.TextureSize(layout, 512), "가로 2 : 세로 1");
        }
    }
}
