using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.XR;

namespace DeltaAux.Input
{
    /// <summary>
    /// Seated VR — aligns the headset tracking position with the seat eye position.
    /// Headset position is relative to the floor (or runtime origin), so using it as-is floats you up by your height.
    /// Once when tracking starts, and on every F7 (recenter): current head position · heading (yaw) → seat eye position · nose direction.
    ///
    /// Inserts an "XR Seat Offset" node between the camera (TrackedPoseDriver) and the rig and moves that node (only when a headset is present).
    /// Does nothing without a headset (desktop · tests unchanged).
    /// </summary>
    [DefaultExecutionOrder(-50)]   // before CockpitDisplay (F7 monitor recenter)
    public sealed class SeatedHeadOrigin : MonoBehaviour
    {
        [Tooltip("Seat eye position (relative to CockpitRig, m) — default = rig origin (in front of the headrest, reticle origin)")]
        public Vector3 seatEye = Vector3.zero;
        [Tooltip("Also turn the head's left/right heading toward the nose on recenter")]
        public bool recenterYaw = true;
        [Tooltip("Frames to wait after tracking starts before aligning (lets initial headset values settle)")]
        public int settleFrames = 10;

        Transform offset;
        int validFrames;
        bool done;

        /// <summary>Whether the last recenter has finished (for tests · display).</summary>
        public bool Recentered => done;

        void Update()
        {
            var hmd = InputSystem.GetDevice<XRHMD>();
            bool tracked = hmd != null && hmd.added && (hmd.trackingState.ReadValue() & (int)UnityEngine.XR.InputTrackingState.Position) != 0;
            if (!tracked) { validFrames = 0; return; }
            if (!done && ++validFrames >= settleFrames) Recenter();
            if (KeyBindings.Pressed(KeyBindings.Recenter)) Recenter();
        }

        /// <summary>Current head location → seat eye position (when a headset is present).</summary>
        public void Recenter()
        {
            if (InputSystem.GetDevice<XRHMD>() == null) return;
            EnsureOffset();
            // camera localPosition/Rotation = head relative to the tracking origin (written every frame by TrackedPoseDriver)
            Vector3 p = transform.localPosition;
            Quaternion r = transform.localRotation;
            Quaternion yaw = recenterYaw ? Quaternion.Euler(0f, -r.eulerAngles.y, 0f) : Quaternion.identity;
            offset.localRotation = yaw;
            offset.localPosition = seatEye - yaw * p;
            done = true;
            Debug.Log($"[VR] Seat recenter — head {p:F2} → eye {seatEye:F2}");
        }

        void EnsureOffset()
        {
            if (offset != null) return;
            var parent = transform.parent;
            var go = new GameObject("XR Seat Offset");
            go.layer = gameObject.layer;
            offset = go.transform;
            offset.SetParent(parent, false);
            transform.SetParent(offset, false);
        }
    }
}
