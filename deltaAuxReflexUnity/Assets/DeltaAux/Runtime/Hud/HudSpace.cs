using UnityEngine;
using UnityEngine.UI;

namespace DeltaAux.Hud
{
    /// <summary>
    /// HUD space — a world-space canvas "floated far out" attached to the cockpit rig (collimated like a real fighter HUD).
    ///   · a flat canvas at distance (default 50 m) in front of the rig (or an AR cube face). 1000 units = ±35° vertically.
    ///   · always drawn on top of other objects (ZTest Always, Overlay render queue).
    ///   · VR: a near flat HUD is out of focus with distant targets and appears doubled → far away it looks like the same depth as targets.
    ///     Fixed to the hull (rig), so the reticle stays on the nose when you turn your head.
    /// Project(world) converts the direction seen from the reference transform origin (= desktop camera position) into HUD unit coordinates.
    /// </summary>
    public sealed class HudSpace : HudSurface
    {
        public readonly Transform rig;
        public readonly float distance;
        public readonly float metersPerUnit;

        public const float HalfFovDeg = 35f;   // 500 units = 35°

        public HudSpace(Transform rig, Camera cam, float distance) : this(rig, rig, cam, distance) { }

        /// <summary>
        /// Splits the projection reference (projectionRef) from the canvas location (canvasParent) — for the all-around monitor AR faces:
        /// projection is relative to the cockpit, while the canvas sits on a distant stage captured by a RenderTexture camera.
        /// </summary>
        public HudSpace(Transform projectionRef, Transform canvasParent, Camera cam, float distance)
        {
            rig = projectionRef;
            this.distance = distance;
            metersPerUnit = 2f * distance * Mathf.Tan(HalfFovDeg * Mathf.Deg2Rad) / 1000f;

            var go = new GameObject("HUD", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler));
            go.layer = canvasParent.gameObject.layer;
            var r = (RectTransform)go.transform;
            r.SetParent(canvasParent, false);
            r.localPosition = new Vector3(0f, 0f, distance);
            r.localRotation = Quaternion.identity;
            r.localScale = Vector3.one * metersPerUnit;
            r.sizeDelta = new Vector2(3000f, 2000f);
            var canvas = go.GetComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.worldCamera = cam;
            go.GetComponent<CanvasScaler>().dynamicPixelsPerUnit = 3f;
            InitContent(r, r.sizeDelta);
        }

        /// <summary>World point → HUD unit coordinates. false if behind.</summary>
        public bool Project(Vector3 world, out Vector2 p)
        {
            Vector3 l = rig.InverseTransformPoint(world);
            if (l.z < 0.05f)
            {
                p = Vector2.zero;
                return false;
            }
            p = new Vector2(l.x, l.y) * (distance / l.z / metersPerUnit);
            return true;
        }

        /// <summary>World direction → HUD coordinates (the point at infinity in that direction from the reference origin).</summary>
        public bool ProjectDir(Vector3 worldDir, out Vector2 p) => Project(rig.position + worldDir * 10000f, out p);

        /// <summary>Angle (°) → HUD units (approximate, relative to screen center).</summary>
        public float DegToUnits(float deg) => Mathf.Tan(deg * Mathf.Deg2Rad) * distance / metersPerUnit;
    }
}
