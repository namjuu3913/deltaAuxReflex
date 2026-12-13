using UnityEngine;

namespace DeltaAux.Flight
{
    /// <summary>
    /// 지면 높이 — 씬의 지형(Terrain)과 물(WaterSurface) 중 높은 쪽 기준 고도. 둘 다 없거나 범위 밖이면 null.
    /// </summary>
    public static class GroundProbe
    {
        /// <summary>world 지점의 지면(또는 수면) 위 고도 (m, 지면 = 0).</summary>
        public static float? AltitudeAgl(Vector3 world)
        {
            float? surface = null;
            foreach (var t in Terrain.activeTerrains)
            {
                if (t == null || t.terrainData == null) continue;
                Vector3 o = t.GetPosition(), s = t.terrainData.size;
                if (world.x < o.x || world.z < o.z || world.x > o.x + s.x || world.z > o.z + s.z) continue;
                surface = o.y + t.SampleHeight(world);
                break;
            }
            foreach (var w in WaterSurface.All)
            {
                if (w == null || !w.Covers(world)) continue;
                if (surface == null || w.Level > surface.Value) surface = w.Level;
            }
            return surface == null ? (float?)null : world.y - surface.Value;
        }
    }
}
