using System.Collections.Generic;
using UnityEngine;

namespace DeltaAux.Flight
{
    /// <summary>
    /// 물 표면 (수평 평면). GroundProbe가 지형과 함께 봄 — 물 위에서는 수면이 "지면" (고도 · 레이더 · 적 배치).
    /// 범위 = 자식 Renderer의 수평 범위, 수면 높이 = 이 오브젝트의 y.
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

        /// <summary>수평으로 world가 수면 범위 안이면 true.</summary>
        public bool Covers(Vector3 world)
        {
            if (_renderer == null) _renderer = GetComponentInChildren<Renderer>(true);
            if (_renderer == null || !_renderer.enabled) return false;
            var b = _renderer.bounds;
            return world.x >= b.min.x && world.x <= b.max.x && world.z >= b.min.z && world.z <= b.max.z;
        }
    }
}
