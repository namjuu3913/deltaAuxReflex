using UnityEngine;

namespace DeltaAux.Hud
{
    /// <summary>
    /// Placement adjustments for one lap console panel (read by LapConsole for layout). Dragging a panel in the Scene view makes LapConsole store the new values
    /// and re-align it (on the arc · TiltAngle · facing the pilot). Rotation from the rotate tool goes into rotationOffset (added on top of the auto-aligned orientation).
    /// You can also edit the numbers in the Inspector.
    /// [SelectionBase]: clicking in the Scene view selects the whole panel rather than the text · gauges inside (click again for inner elements).
    /// </summary>
    [SelectionBase]
    [DisallowMultipleComponent]
    public sealed class LapPanel : MonoBehaviour
    {
        [Tooltip("Row panels: angle rotated along the arc from the default slot (°, + = right)")]
        public float angleOffset;
        [Tooltip("Lower panel (hologram): left/right from the center panel face (m, + = right)")]
        public float sideOffset;
        [Tooltip("Toward the top of the screen (m, along the tilted face)")]
        public float heightOffset;
        [Tooltip("Forward/back (m) — row panels: perpendicular to the panel face, - = pulled toward the seat · lower slot: perpendicular to the reference face")]
        public float depthOffset;
        [Tooltip("Rotation added on top of the auto-aligned orientation (°): x = lay back further · y = turn left/right · z = tilt (roll). Not used for the 3D sphere map")]
        public Vector3 rotationOffset;
        [Tooltip("Panel scale — text · gauges grow together (LapConsole > Fit Main Console To Gap writes it for the main console). For the 3D sphere map use HoloRadius")]
        [Min(0.05f)] public float scale = 1f;
        [Tooltip("Lower slot only: follows the center panel (off = independent of the center panel — relative to the default slot)")]
        public bool followCenter = true;

        void OnValidate()
        {
            var lap = GetComponentInParent<LapConsole>();
            if (lap != null) lap.MarkDirty();
        }

        [ContextMenu("Reset Position Offsets")]
        public void ResetOffsets()
        {
#if UNITY_EDITOR
            UnityEditor.Undo.RecordObject(this, "Reset Lap Panel");
#endif
            angleOffset = sideOffset = heightOffset = depthOffset = 0f;
            rotationOffset = Vector3.zero;
            OnValidate();
        }
    }
}
