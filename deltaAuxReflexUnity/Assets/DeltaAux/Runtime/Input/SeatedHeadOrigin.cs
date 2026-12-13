using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.XR;

namespace DeltaAux.Input
{
    /// <summary>
    /// 앉은 자세 VR — 헤드셋 추적 위치를 좌석 눈 위치에 맞춘다.
    /// 헤드셋 위치는 바닥(또는 런타임 원점) 기준이라 그대로 쓰면 키만큼 위로 떠 버린다.
    /// 추적이 잡히면 한 번, 그리고 F7(정면 재설정)마다: 지금 머리 위치 · 방향(yaw) → 좌석 눈 위치 · 기수 방향.
    ///
    /// 카메라(TrackedPoseDriver)와 리그 사이에 "XR Seat Offset" 노드를 끼워 그 노드를 옮긴다 (헤드셋이 있을 때만).
    /// 헤드셋이 없으면 아무것도 하지 않음 (데스크톱 · 테스트 그대로).
    /// </summary>
    [DefaultExecutionOrder(-50)]   // CockpitDisplay(F7 모니터 재설정)보다 먼저
    public sealed class SeatedHeadOrigin : MonoBehaviour
    {
        [Tooltip("좌석 눈 위치 (CockpitRig 기준, m) — 기본 = 리그 원점 (좌석 머리 받침 앞, 조준선 원점)")]
        public Vector3 seatEye = Vector3.zero;
        [Tooltip("재설정 때 머리 좌우 방향도 기수 쪽으로")]
        public bool recenterYaw = true;
        [Tooltip("추적이 잡힌 뒤 몇 프레임 기다렸다 맞출지 (헤드셋 초기 값 안정화)")]
        public int settleFrames = 10;

        Transform offset;
        int validFrames;
        bool done;

        /// <summary>마지막 재설정이 끝났는가 (테스트 · 표시용).</summary>
        public bool Recentered => done;

        void Update()
        {
            var hmd = InputSystem.GetDevice<XRHMD>();
            bool tracked = hmd != null && hmd.added && (hmd.trackingState.ReadValue() & (int)UnityEngine.XR.InputTrackingState.Position) != 0;
            if (!tracked) { validFrames = 0; return; }
            if (!done && ++validFrames >= settleFrames) Recenter();
            if (KeyBindings.Pressed(KeyBindings.Recenter)) Recenter();
        }

        /// <summary>지금 머리 자리 → 좌석 눈 위치 (헤드셋이 있을 때).</summary>
        public void Recenter()
        {
            if (InputSystem.GetDevice<XRHMD>() == null) return;
            EnsureOffset();
            // 카메라 localPosition/Rotation = 추적 원점 기준 머리 (TrackedPoseDriver가 매 프레임 씀)
            Vector3 p = transform.localPosition;
            Quaternion r = transform.localRotation;
            Quaternion yaw = recenterYaw ? Quaternion.Euler(0f, -r.eulerAngles.y, 0f) : Quaternion.identity;
            offset.localRotation = yaw;
            offset.localPosition = seatEye - yaw * p;
            done = true;
            Debug.Log($"[VR] 좌석 기준 재설정 — 머리 {p:F2} → 눈 {seatEye:F2}");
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
