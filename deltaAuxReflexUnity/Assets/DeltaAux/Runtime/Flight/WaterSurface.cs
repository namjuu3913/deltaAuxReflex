using System.Collections.Generic;
using UnityEngine;

namespace DeltaAux.Flight
{
    /// <summary>
    /// Water surface (horizontal plane). GroundProbe checks it together with terrain — over water, the surface is the "ground" (altitude · radar · enemy placement).
    /// Extent = horizontal bounds of child Renderers, surface height = this object's y.
    /// </summary>
    [ExecuteAlways]
    public class WaterSurface : MonoBehaviour
    {
        public static readonly List<WaterSurface> All = new List<WaterSurface>();

        Renderer _renderer;

        void OnEnable()
        {
            _renderer = GetComponentInChildren<Renderer>(true);
            if (!All.Contains(this)) All.Add(this);
        }

        void OnDisable() => All.Remove(this);

        public float Level => transform.position.y;

        /// <summary>True if world lies horizontally within the water surface bounds.</summary>
        public bool Covers(Vector3 world)
        {
            if (_renderer == null) _renderer = GetComponentInChildren<Renderer>(true);
            if (_renderer == null || !_renderer.enabled) return false;
            var b = _renderer.bounds;
            return world.x >= b.min.x && world.x <= b.max.x && world.z >= b.min.z && world.z <= b.max.z;
        }
    }
}
