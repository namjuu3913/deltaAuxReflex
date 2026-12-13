using System;
using DeltaAux.AI;
using DeltaAux.Flight;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.XR;

namespace DeltaAux.Input
{
    /// <summary>
    /// 시선 조준 (Godot hud/gaze_reticle.gd의 판정 부분 — 그리기는 TacticalHud).
    ///
    /// 외부 아이트래커(Backend_python/eyetracker/hybrid_eye_tracker.py)가 UDP 127.0.0.1:4242로 보내는 시선 좌표:
    ///   8바이트 '&lt;ff' = (gaze_x, gaze_y), 0~1 정규화(위가 0) 또는 모니터 픽셀 좌표 (1.5를 넘으면 자동으로 픽셀 모드)
    /// 시선 조준 버튼(PilotCommand.gazeAim: 마우스 앞 버튼 · Alt · HOTAS 왼손 2 · VR 왼 스틱 클릭)을 누르는 동안:
    ///   · 실제 시선 위치(GazeViewport)가 부드럽게 따라감 (followSpeed)
    ///   · 조준 서클(AimViewport)은 락온 대상이 있으면 그 적에 달라붙음 (snapSpeed), 없으면 시선 위치
    ///   · ShipTargeting이 시선 방향을 조준 기준으로 씀 (우클릭 없이 시선 주변 적 자동 락온)
    /// 신호가 signalTimeout 동안 없으면 버튼을 눌러도 비활성 (HUD "HMD NO SIGNAL").
    /// VR 헤드셋 시선: xrGaze = EyeTracking이면 OpenXR Eye Gaze Interaction(&lt;EyeGaze&gt;/pose)을 읽어 같은 경로(FeedDirection)로 넣는다
    ///   (OpenXR 설정에서 Eye Gaze Interaction Profile을 켜야 함). HeadForward = 머리 정면을 시선으로 (아이트래킹 없는 헤드셋).
    ///   → 락온 판정 · 조준 서클 · 락온 효과음은 데스크톱 아이트래커와 똑같이 동작.
    ///
    /// VR 머리 방향 조준 (vrHeadAim, 기본 켬): 헤드셋이 있으면 눈 대신 머리 정면을 시선으로 쓰고,
    ///   버튼 없이 머리가 중앙 원형 UI(롤 링, 기수 기준 autoAimEnterDeg 12.4°)를 벗어나면 자동으로 시선 조준(Y자 조준선 · 주변 적 자동 락온),
    ///   다시 영역 안으로 들어오면(autoHysteresisDeg 여유) 해제 → 평소처럼 기수 락온.
    /// </summary>
    public sealed class GazeTracker : MonoBehaviour
    {
        public bool receive = true;
        public int listenPort = 4242;
        public float followSpeed = 25f;
        public float snapSpeed = 30f;
        public float signalTimeout = 0.5f;

        public enum XrGazeMode { Off, EyeTracking, HeadForward }
        [Tooltip("VR 헤드셋 시선 입력 (헤드셋이 없으면 무시)")]
        public XrGazeMode xrGaze = XrGazeMode.EyeTracking;
        [Tooltip("실제 헤드셋(머리 방향 · 눈)을 읽음. 테스트는 끔 — 헤드셋이 연결돼 있어도 Feed()로 넣은 시선만 씀")]
        public bool readXrDevices = true;

        [Header("VR 머리 방향 조준")]
        [Tooltip("VR에서 머리 방향을 시선으로 쓰고, 중앙 락온 영역을 벗어나면 버튼 없이 자동 시선 조준")]
        public bool vrHeadAim = true;
        [Tooltip("자동 시작 각도 (기수 기준 °) — 기본 = 중앙 원형 UI(롤 링) 반경 12.4°. 0이면 ShipTargeting.lockConeDeg")]
        public float autoAimEnterDeg = 12.4f;
        [Tooltip("영역 안으로 돌아올 때 이만큼 더 들어와야 해제 (°, 경계에서 깜빡임 방지)")]
        public float autoHysteresisDeg = 3f;

        /// <summary>머리(시선)가 락온 영역을 벗어나 자동 시선 조준 중.</summary>
        public bool AutoActive { get; private set; }
        /// <summary>자동 시선 조준이 켜지는 각도 (°).</summary>
        public float AutoEnterAngle => autoAimEnterDeg > 0f ? autoAimEnterDeg : targeting != null ? targeting.lockConeDeg : 23.6f;

        /// <summary>마지막 시선 신호의 방향 (월드, 조준 활성과 무관) — 미사일 시선 락온용.</summary>
        public Vector3 RawDirection => cam != null ? cam.ViewportPointToRay(new Vector3(RawNormalized.x, 1f - RawNormalized.y, 0f)).direction : transform.forward;

        /// <summary>마지막 시선 방향이 기수에서 벌어진 각도 (°).</summary>
        public float OffAxisDeg { get; private set; }

        /// <summary>마지막 시선 입력 출처: "udp" · "xr-eye" · "xr-head" · "feed".</summary>
        public string Source { get; private set; } = "";

        /// <summary>버튼을 누르고 있음.</summary>
        public bool Held { get; private set; }
        /// <summary>시선 조준 중 (버튼 + 신호 + 억제 아님).</summary>
        public bool IsActive { get; private set; }
        /// <summary>조준 서클이 락온 대상에 붙어 있음.</summary>
        public bool IsSnapped { get; private set; }
        /// <summary>true면 비활성 (미사일 Alt 커서 중) — ShipTargeting이 설정.</summary>
        public bool Suppressed { get; set; }
        /// <summary>실제 시선 (뷰포트 0~1, 아래가 0 — Unity 규약). 비활성이면 중앙.</summary>
        public Vector2 GazeViewport { get; private set; } = new Vector2(0.5f, 0.5f);
        /// <summary>조준 서클 (뷰포트 0~1).</summary>
        public Vector2 AimViewport { get; private set; } = new Vector2(0.5f, 0.5f);
        /// <summary>마지막으로 받은 정규화 시선 (0~1, 위가 0 — 아이트래커 규약).</summary>
        public Vector2 RawNormalized { get; private set; } = new Vector2(0.5f, 0.5f);
        public bool HasSignal => sincePacket < signalTimeout;

        public event Action<bool> SignalChanged;

        /// <summary>조준 서클이 달라붙을 대상의 월드 위치 (ShipTargeting이 채움). null이면 없음.</summary>
        public Func<Vector3?> SnapTarget { get; set; }

        ShipFlight ship;
        Camera cam;
        UdpEndpoint udp;
        float sincePacket = float.PositiveInfinity;
        bool pixelMode, prevSignal;
        Combat.ShipTargeting targeting;
        InputAction eyeRotation, eyeTracked;

        void Awake()
        {
            ship = GetComponent<ShipFlight>();
            cam = GetComponentInChildren<Camera>();
        }

        void OnEnable()
        {
            if (xrGaze == XrGazeMode.EyeTracking)
            {
                eyeRotation = new InputAction("EyeGazeRotation", InputActionType.Value, "<EyeGaze>/pose/rotation", expectedControlType: "Quaternion");
                eyeTracked = new InputAction("EyeGazeTracked", InputActionType.Value, "<EyeGaze>/pose/isTracked", expectedControlType: "Button");
                eyeRotation.Enable();
                eyeTracked.Enable();
            }
            if (!receive) return;
            udp = UdpEndpoint.Listen(listenPort);
            UdpEndpoint.Warn("GazeTracker", $"127.0.0.1:{listenPort} 바인드", udp);
        }

        void OnDisable()
        {
            udp?.Dispose();
            udp = null;
            eyeRotation?.Dispose();
            eyeTracked?.Dispose();
            eyeRotation = eyeTracked = null;
        }

        /// <summary>
        /// 시선 방향 하나 (월드). 카메라 뷰포트로 바꿔 Feed와 같은 경로로 — VR 시선 · 테스트용.
        /// 카메라 뒤쪽이면 무시.
        /// </summary>
        public void FeedDirection(Vector3 worldDir, string source = "feed")
        {
            if (cam == null || worldDir.sqrMagnitude < 1e-8f) return;
            Vector3 vp = cam.WorldToViewportPoint(cam.transform.position + worldDir.normalized * 100f);
            if (vp.z <= 0f) return;
            RawNormalized = new Vector2(Mathf.Clamp01(vp.x), Mathf.Clamp01(1f - vp.y));   // 픽셀 모드 판정 거치지 않음
            sincePacket = 0f;
            Source = source;
            OffAxisDeg = Vector3.Angle(transform.forward, worldDir);   // 기체(콕핏) 기수 기준
        }

        void PollXrGaze()
        {
            if (cam == null || !readXrDevices) return;
            if (vrHeadAim && XRSettings.isDeviceActive)
            {
                FeedDirection(cam.transform.forward, "xr-head");   // 머리 정면 = 시선
                return;
            }
            if (xrGaze == XrGazeMode.Off) return;
            if (xrGaze == XrGazeMode.EyeTracking)
            {
                if (eyeTracked == null || eyeTracked.activeControl == null || eyeTracked.ReadValue<float>() < 0.5f) return;
                Quaternion q = eyeRotation.ReadValue<Quaternion>();
                if (Mathf.Abs(q.x) + Mathf.Abs(q.y) + Mathf.Abs(q.z) + Mathf.Abs(q.w) < 1e-4f) return;
                // 시선 자세는 추적 공간(= 카메라의 부모, 콕핏 리그) 기준
                Transform space = cam.transform.parent != null ? cam.transform.parent : transform;
                FeedDirection(space.rotation * (q * Vector3.forward), "xr-eye");
            }
            else if (XRSettings.isDeviceActive) FeedDirection(cam.transform.forward, "xr-head");
        }

        /// <summary>시선 좌표 하나 (0~1 위가 0, 또는 픽셀). 리플레이 · 테스트 · HMD 시선용.</summary>
        public void Feed(Vector2 raw)
        {
            if (raw.x > 1.5f || raw.y > 1.5f) pixelMode = true;
            if (pixelMode)
            {
                var d = Display.main;
                raw = new Vector2(raw.x / Mathf.Max(d.systemWidth, 1), raw.y / Mathf.Max(d.systemHeight, 1));
            }
            RawNormalized = new Vector2(Mathf.Clamp01(raw.x), Mathf.Clamp01(raw.y));
            sincePacket = 0f;
            Source = "feed";
        }

        void Update()
        {
            if (udp != null)
            {
                byte[] latest = null;
                foreach (var p in udp.Poll()) if (p.Length == 8) latest = p;   // 밀린 건 버리고 최신만
                if (latest != null)
                {
                    Feed(new Vector2(BitConverter.ToSingle(latest, 0), BitConverter.ToSingle(latest, 4)));
                    Source = "udp";
                }
            }
            PollXrGaze();
            float dt = Time.deltaTime;
            sincePacket += dt;
            if (HasSignal != prevSignal)
            {
                prevSignal = HasSignal;
                SignalChanged?.Invoke(prevSignal);
            }

            // 자동 시선 조준: VR 머리 방향이 중앙 락온 영역을 벗어나면 (버튼 불필요)
            if (targeting == null) targeting = GetComponent<Combat.ShipTargeting>();
            float enter = AutoEnterAngle;
            bool head = vrHeadAim && HasSignal && Source == "xr-head";
            AutoActive = head && (AutoActive ? OffAxisDeg > enter - autoHysteresisDeg : OffAxisDeg > enter);
            Held = (ship != null && ship.Command.gazeAim) || AutoActive;
            bool was = IsActive;
            IsActive = Held && HasSignal && !Suppressed;
            Vector2 target = new Vector2(RawNormalized.x, 1f - RawNormalized.y);
            if (IsActive && !was)
            {
                // 첫 프레임: 중앙에서 미끄러져 오지 않고 시선 위치에서 바로 시작 (지나가며 엉뚱한 적을 잡지 않게)
                GazeViewport = target;
                AimViewport = target;
            }
            if (IsActive)
            {
                GazeViewport = Vector2.Lerp(GazeViewport, target, Mathf.Min(dt * followSpeed, 1f));
                Vector3? snap = SnapTarget?.Invoke();
                IsSnapped = false;
                if (snap.HasValue && cam != null)
                {
                    Vector3 vp = cam.WorldToViewportPoint(snap.Value);
                    if (vp.z > 0f)
                    {
                        IsSnapped = true;
                        AimViewport = Vector2.Lerp(AimViewport, new Vector2(vp.x, vp.y), Mathf.Min(dt * snapSpeed, 1f));
                    }
                }
                if (!IsSnapped) AimViewport = Vector2.Lerp(AimViewport, GazeViewport, Mathf.Min(dt * snapSpeed, 1f));
            }
            else
            {
                GazeViewport = AimViewport = new Vector2(0.5f, 0.5f);
                IsSnapped = false;
            }
        }

        /// <summary>실제 시선 방향 (월드).</summary>
        public Vector3 GazeDirection => cam != null ? cam.ViewportPointToRay(new Vector3(GazeViewport.x, GazeViewport.y, 0f)).direction : transform.forward;

        /// <summary>조준 서클 방향 (월드).</summary>
        public Vector3 AimDirection => cam != null ? cam.ViewportPointToRay(new Vector3(AimViewport.x, AimViewport.y, 0f)).direction : transform.forward;

        public Vector3 Origin => cam != null ? cam.transform.position : transform.position;
    }
}
