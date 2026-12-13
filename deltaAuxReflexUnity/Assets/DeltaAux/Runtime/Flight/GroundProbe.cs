using UnityEngine;

namespace DeltaAux.Flight
{
    /// <summary>
    /// Ground height — altitude above the higher of the scene's terrain (Terrain) and water (WaterSurface). null if neither exists or out of range.
    /// </summary>
    public static class GroundProbe
    {
        /// <summary>Altitude of a world point above the ground (or water surface) (m, ground = 0).</summary>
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
