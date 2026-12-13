using System;
using UnityEngine;

namespace DeltaAux.Input
{
    /// <summary>HOTAS 물리 축 하나가 어떤 조종 축으로 갈지.</summary>
    public enum HotasAxisTarget { None, Pitch, Yaw, Roll, Sway, Heave, Surge, SpeedLimit }

    [Serializable]
    public struct HotasAxisBinding
    {
        public HotasAxisTarget target;
        public bool invert;

        public HotasAxisBinding(HotasAxisTarget target, bool invert = false)
        {
            this.target = target;
            this.invert = invert;
        }
    }

    /// <summary>
    /// 입력 감도·데드존·축 배치. Project 창에서 Create → DeltaAux → Pilot Input Settings로 만들어
    /// PilotInput에 넣는다. 비워 두면 아래 기본값을 쓴다.
    /// </summary>
    [CreateAssetMenu(menuName = "DeltaAux/Pilot Input Settings", fileName = "PilotInputSettings")]
    public sealed class PilotInputSettings : ScriptableObject
    {
        [Header("Keyboard + Mouse (Godot player.gd와 같은 값)")]
        public bool enableKeyboardMouse = true;
        [Tooltip("마우스 이동 1픽셀당 가상 스틱 변화량")]
        public float mouseSensitivity = 0.015f;
        [Tooltip("가상 스틱이 중앙으로 돌아오는 속도 (0 = 안 돌아옴)")]
        public float stickRecenterSpeed = 10f;
        public float mouseDeadzone = 0.03f;
        public bool invertMouseY = false;

        [Header("HOTAS — Thrustmaster T.16000M FCS Space Sim Duo")]
        public bool enableHotas = true;
        [Tooltip("이 이름이 들어간 조이스틱만 자동으로 씀. 그 밖의 장치(키보드 수신기 · 페달 진동기 등)는 F9 후 트리거를 당겨야 허용")]
        public string[] hotasAllowProducts = { "T.16000M", "T16000M", "Thrustmaster" };
        public float hotasDeadzone = 0.05f;
        [Range(0f, 1f)] public float hotasExpo = 0.3f;
        [Tooltip("오른손 스틱 (회전)")]
        public HotasAxisBinding rightX = new HotasAxisBinding(HotasAxisTarget.Roll);
        [Tooltip("앞으로 밀면 +Y → 기수 내림이 되도록 invert")]
        public HotasAxisBinding rightY = new HotasAxisBinding(HotasAxisTarget.Pitch, invert: true);
        public HotasAxisBinding rightTwist = new HotasAxisBinding(HotasAxisTarget.Yaw);
        public HotasAxisBinding rightSlider = new HotasAxisBinding(HotasAxisTarget.None);
        [Tooltip("왼손 스틱 (이동)")]
        public HotasAxisBinding leftX = new HotasAxisBinding(HotasAxisTarget.Sway);
        public HotasAxisBinding leftY = new HotasAxisBinding(HotasAxisTarget.Surge);
        public HotasAxisBinding leftTwist = new HotasAxisBinding(HotasAxisTarget.Heave);
        [Tooltip("스로틀 슬라이더 → 최대 속력 제한 (앞으로 밀면 빠르게)")]
        public HotasAxisBinding leftSlider = new HotasAxisBinding(HotasAxisTarget.SpeedLimit, invert: true);

        [Header("VR 컨트롤러 (OpenXR)")]
        public bool enableXR = true;
        public float xrDeadzone = 0.15f;
        [Range(0f, 1f)] public float xrExpo = 0.2f;
        [Tooltip("오른 스틱 앞으로 = 기수 내림 (비행기식). 끄면 앞으로 = 기수 올림")]
        public bool xrAviationPitch = true;

        [Header("기동 감도 (회전 — 모든 장치 공통, 게임 안 F1 메뉴에서도 조절)")]
        [Tooltip("피치 · 요 · 롤 입력 배율 기본값 (0.25 ~ 2). 1보다 작으면 느리고 정밀, 크면 조금만 밀어도 빨리 돎 (최대 회전 속도는 기체 그대로)")]
        public ManeuverSensitivity maneuverSensitivity = ManeuverSensitivity.Default;
        [Tooltip("F1 메뉴에서 바꾼 감도를 저장하고 다음 실행 때 불러옴 (끄면 늘 위 기본값으로 시작)")]
        public bool rememberManeuverSensitivity = true;

        [Header("공통")]
        [Tooltip("이 값보다 큰 축 입력이 있어야 '조종 중'으로 본다 (L4 무반응 판정)")]
        public float activityThreshold = 0.05f;
    }
}
