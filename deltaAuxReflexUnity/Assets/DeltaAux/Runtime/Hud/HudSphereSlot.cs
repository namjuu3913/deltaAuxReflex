using UnityEngine;
using UnityEngine.UI;

namespace DeltaAux.Hud
{
    /// <summary>
    /// One small HUD surface on the spherical monitor — draws one target marker (enemy ▽ · missile △ · lock brackets · lead X etc.).
    /// Drawn on an AR cube face, markers get clipped or stretched at face edges (±45°) and look angular, so each marker gets a canvas
    /// (MonitorUiCanvas + curved UI shader) on the monitor sphere in its direction and is drawn around the canvas origin.
    /// Units are the same angles as at the AR face center (drawn with the same Godot code · same size).
    /// Perspective (VR stereo): markers sit at the target's real distance (depth) and scale with distance, so the apparent size is constant and the depth matches the target.
    /// TacticalHud borrows as many as needed each frame and hides the rest.
    /// </summary>
    public sealed class HudSphereSlot : HudSurface
    {
        public readonly MonitorUiCanvas canvas;
        /// <summary>Current distance from the eye to this surface (m).</summary>
        public float radius => canvas.radius;
        /// <summary>Angle of one canvas unit (radians).</summary>
        public readonly float radPerUnit;

        static Material curvedBase;

        public HudSphereSlot(Transform pivot, float radius, float radPerUnit, int index)
        {
            this.radPerUnit = radPerUnit;
            var go = new GameObject($"AR Marker {index}", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler));
            go.layer = pivot.gameObject.layer;
            var r = (RectTransform)go.transform;
            r.SetParent(pivot, false);
            r.localScale = Vector3.one * (radius * radPerUnit);
            r.sizeDelta = new Vector2(400f, 400f);
            go.GetComponent<Canvas>().renderMode = RenderMode.WorldSpace;
            go.GetComponent<CanvasScaler>().dynamicPixelsPerUnit = 3f;
            canvas = go.AddComponent<MonitorUiCanvas>();
            canvas.radius = radius;
            canvas.Apply();
            InitContent(r, r.sizeDelta);
        }

        protected override Material OverlayBase()
        {
            if (curvedBase == null) curvedBase = MonitorUiCanvas.CreateTempMaterial();
            return curvedBase != null ? curvedBase : base.OverlayBase();
        }

        protected override void OnGraphicCreated(Graphic g)
        {
            var cm = g.gameObject.AddComponent<MonitorCurveMesh>();
            cm.radius = radius;
        }

        /// <summary>
        /// Moves to a direction (parent coordinates) relative to the monitor origin (eye). depth = distance from the eye (m, 0 = unchanged) —
        /// scaled with distance so the apparent size stays the same and only the VR stereo depth matches the target.
        /// </summary>
        public void Place(Vector3 localDir, float depth = 0f)
        {
            if (localDir.sqrMagnitude < 1e-8f) return;
            localDir.Normalize();
            if (depth > 0f && !Mathf.Approximately(depth, canvas.radius))
            {
                canvas.radius = depth;
                canvas.transform.localScale = Vector3.one * (depth * radPerUnit);
            }
            canvas.yawDeg = Mathf.Atan2(localDir.x, localDir.z) * Mathf.Rad2Deg;
            canvas.pitchDeg = Mathf.Clamp(Mathf.Asin(Mathf.Clamp(localDir.y, -1f, 1f)) * Mathf.Rad2Deg, -89f, 89f);
            canvas.Apply();
        }

        /// <summary>
        /// World point → Godot coordinates on this surface (origin = surface center, y down is +). Inverts the MonitorUI shader bending (arc length):
        /// direction relative to the surface → (horizontal angle, vertical angle) → units. false if more than 90° from the surface center.
        /// </summary>
        public bool Project(Vector3 world, out Vector2 g)
        {
            g = Vector2.zero;
            var t = canvas.transform;
            Vector3 eye = t.parent != null ? t.parent.position : t.position - t.forward * radius;
            Vector3 d = t.InverseTransformDirection(world - eye);
            if (d.sqrMagnitude < 1e-8f) return false;
            d.Normalize();
            float a = Mathf.Atan2(d.x, d.z), b = Mathf.Asin(Mathf.Clamp(d.y, -1f, 1f));
            if (Mathf.Abs(a) > Mathf.PI * 0.5f) return false;
            g = new Vector2(a / radPerUnit, -b / radPerUnit);
            return true;
        }
    }
}
