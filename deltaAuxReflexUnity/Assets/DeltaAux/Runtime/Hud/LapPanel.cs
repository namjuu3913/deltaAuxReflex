using UnityEngine;

namespace DeltaAux.Hud
{
    /// <summary>
    /// 랩 콘솔 패널 하나의 위치 조정값 (LapConsole이 읽어 배치). Scene 뷰에서 패널을 끌면 LapConsole이 이 값으로 바꿔 저장하고
    /// 다시 정렬한다 (원호 위 · TiltAngle · 조종사를 향함). 회전 도구로 돌린 만큼은 rotationOffset으로 (자동 정렬 방향 위에 더함).
    /// 인스펙터에서 숫자로 고쳐도 된다.
    /// [SelectionBase]: Scene 뷰에서 클릭하면 안쪽 글자 · 게이지가 아니라 패널 전체가 선택됨 (한 번 더 클릭하면 안쪽 요소).
    /// </summary>
    [SelectionBase]
    [DisallowMultipleComponent]
    public sealed class LapPanel : MonoBehaviour
    {
        [Tooltip("줄 패널: 원호를 따라 기본 자리에서 돌린 각도 (°, + = 오른쪽)")]
        public float angleOffset;
        [Tooltip("아래 패널(홀로그램): 중앙 패널 면에서 좌우 (m, + = 오른쪽)")]
        public float sideOffset;
        [Tooltip("화면 위쪽 방향으로 (m, 기울어진 면을 따라)")]
        public float heightOffset;
        [Tooltip("앞뒤 (m) — 줄 패널: 패널 면에 수직, - = 조종석 쪽으로 당김 · 아래 슬롯: 기준 면에 수직")]
        public float depthOffset;
        [Tooltip("자동 정렬 방향 위에 더하는 회전 (°): x = 더 눕힘 · y = 좌우로 돌림 · z = 기울여 돌림(롤). 3D 구형 맵에는 안 씀")]
        public Vector3 rotationOffset;
        [Tooltip("패널 크기 배율 — 글자 · 게이지가 함께 커짐 (LapConsole > Fit Main Console To Gap이 메인 콘솔에 씀). 3D 구형 맵은 HoloRadius로")]
        [Min(0.05f)] public float scale = 1f;
        [Tooltip("아래 슬롯만: 중앙 패널을 따라 움직임 (끄면 중앙 패널과 상관없이 따로 — 기본 자리 기준)")]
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
