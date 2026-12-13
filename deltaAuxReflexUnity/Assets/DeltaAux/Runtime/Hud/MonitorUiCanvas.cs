using UnityEngine;
using UnityEngine.UI;

namespace DeltaAux.Hud
{
    /// <summary>
    /// UI canvas on the all-around monitor — attaches the canvas to the monitor sphere and draws it bent (works in the editor too).
    /// Parent origin = the pilot's eye (VR HUD Panels root). The canvas center sits radius away in its direction (yaw · pitch),
    /// and the MonitorUI shader bends the canvas content onto a sphere of the same radius (as if printed on the monitor surface · arc length preserved).
    ///
    /// Dragging with the move tool in the Scene view changes yaw · pitch to the dragged direction and snaps it back onto the sphere.
    /// Size via the Rect tool · Width/Height; text · gauges are edited in the children as usual. Turn snap off for free placement.
    /// Newly added Images · Texts automatically get the curved material (uiMaterial) and MonitorCurveMesh.
    /// (Selection outlines · click areas are computed by Unity as flat rectangles → pick edge elements in the Hierarchy or
    ///  temporarily view flat via Tools > Monitor UI > Flat Preview to edit)
    /// Unity angles: yaw + = right, pitch + = up.
    /// </summary>
    [ExecuteAlways]
    [DisallowMultipleComponent]
    public sealed class MonitorUiCanvas : MonoBehaviour
    {
        public static readonly int EyeId = Shader.PropertyToID("_MonitorEye");
        public static readonly int FlatId = Shader.PropertyToID("_MonitorUiFlat");
        public const string ShaderName = "DeltaAux/MonitorUI";

        [Tooltip("Snap to the monitor sphere (off = free placement)")]
        public bool snap = true;
        [Tooltip("Eye to canvas center (m) — slightly inside the monitor (3.5 m)")]
        [Min(0.3f)] public float radius = 3.4f;
        [Range(-180f, 180f)] public float yawDeg;
        [Range(-89f, 89f)] public float pitchDeg;
        [Tooltip("Canvas tilt (°)")]
        [Range(-180f, 180f)] public float rollDeg;
        [Tooltip("Spherical UI material (DeltaAux/MonitorUI). Applied automatically to Graphics in the canvas with no material set")]
        public Material uiMaterial;
        [Tooltip("Curve piece size (°)")]
        [Range(0.5f, 10f)] public float segmentDeg = 2f;

        Vector3 lastPos;
        bool applied;
        int lastChildCount = -1;
        float nextScan;

        void OnEnable()
        {
            Apply();
            Conform();
        }

        void OnValidate()
        {
            Apply();
            lastChildCount = -1;
        }

        void Update()
        {
            if (Application.isPlaying) return;
            if (snap && applied && (transform.localPosition - lastPos).sqrMagnitude > 1e-8f)
            {
                // if dragged with the move tool, use that direction as the new yaw · pitch
                Vector3 d = transform.localPosition;
                if (d.sqrMagnitude > 1e-6f)
                {
                    d.Normalize();
                    yawDeg = Mathf.Atan2(d.x, d.z) * Mathf.Rad2Deg;
                    pitchDeg = Mathf.Clamp(Mathf.Asin(Mathf.Clamp(d.y, -1f, 1f)) * Mathf.Rad2Deg, -89f, 89f);
                }
            }
            Apply();
            // apply the curve to newly added Images · Texts (editor only, lightweight)
            int cc = transform.hierarchyCount;
            if (cc != lastChildCount || Time.realtimeSinceStartup > nextScan)
            {
                lastChildCount = cc;
                nextScan = Time.realtimeSinceStartup + 1f;
                Conform();
            }
        }

        void LateUpdate() => PublishEye();

        /// <summary>Passes the eye position (parent origin) to the shader.</summary>
        public void PublishEye()
        {
            var eye = transform.parent != null ? transform.parent.position : transform.position - transform.forward * radius;
            Shader.SetGlobalVector(EyeId, new Vector4(eye.x, eye.y, eye.z, 1f));
        }

        /// <summary>Unit vector in the yaw · pitch direction (parent space).</summary>
        public Vector3 Direction => Quaternion.Euler(-pitchDeg, yawDeg, 0f) * Vector3.forward;

        /// <summary>Angle of one canvas unit (°, on the sphere).</summary>
        public float DegPerUnit => transform.localScale.x / radius * Mathf.Rad2Deg;

        public void Apply()
        {
            PublishEye();
            if (!snap) return;
            var rot = Quaternion.Euler(-pitchDeg, yawDeg, 0f);
            transform.localRotation = rot * Quaternion.Euler(0f, 0f, rollDeg);   // canvas front (+Z) = view direction
            transform.localPosition = rot * Vector3.forward * radius;
            lastPos = transform.localPosition;
            applied = true;
        }

        /// <summary>Applies the curved material · mesh subdivision to every Graphic in the canvas (those with an explicit material are left alone).</summary>
        public void Conform()
        {
            if (uiMaterial == null) return;
            foreach (var g in GetComponentsInChildren<Graphic>(true))
            {
                if (g.material == g.defaultMaterial || g.material == null) g.material = uiMaterial;
                var cm = g.GetComponent<MonitorCurveMesh>();
                if (cm == null) cm = g.gameObject.AddComponent<MonitorCurveMesh>();
                if (!Mathf.Approximately(cm.radius, radius) || !Mathf.Approximately(cm.segmentDeg, segmentDeg))
                {
                    cm.radius = radius;
                    cm.segmentDeg = segmentDeg;
                    g.SetVerticesDirty();
                }
            }
        }

        /// <summary>Spherical UI material (temporary at runtime when there is no asset).</summary>
        public static Material CreateTempMaterial()
        {
            var sh = Shader.Find(ShaderName);
            if (sh == null)
            {
                Debug.LogWarning($"[MonitorUiCanvas] {ShaderName} shader not found — UI drawn flat");
                return null;
            }
            return new Material(sh) { name = "MonitorUI (temp)" };
        }
    }
}
