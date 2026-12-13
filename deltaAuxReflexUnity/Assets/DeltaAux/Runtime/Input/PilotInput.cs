using System;
using System.Collections.Generic;
using UnityEngine;

namespace DeltaAux.Input
{
    /// <summary>
    /// 조종사 입력의 단일 창구. 연결된 모든 장치(키보드·마우스 / HOTAS / VR)를 매 프레임 읽어
    /// 하나의 PilotCommand로 합친다. 게임 코드는 장치를 몰라도 되고 이것만 본다.
    ///
    /// 사용:
    ///   · 축·누르고 있는 버튼: FixedUpdate에서 Current를 읽어도 된다.
    ///   · one-shot(미사일·무기 선택 등): Update에서 읽거나 CommandUpdated 이벤트로 받는다.
    ///     (FixedUpdate는 프레임마다 0번 또는 여러 번 돌아서 one-shot을 놓치거나 두 번 볼 수 있음)
    ///
    /// AI 개입(L1~L4)은 이 값을 바꾸지 않는다 — 조종사 입력 원본으로 남기고, 블렌딩은 비행 계층에서.
    /// </summary>
    [DefaultExecutionOrder(-100)]
    public sealed class PilotInput : MonoBehaviour
    {
        [Tooltip("비워 두면 기본값")]
        public PilotInputSettings settings;

        [Tooltip("지금 적용 중인 기동 감도 (실행 중 Inspector · F1 메뉴로 바꿈). 시작 때 settings 기본값 → 저장된 값 순으로 덮어씀")]
        [SerializeField] ManeuverSensitivity maneuverSensitivity = ManeuverSensitivity.Default;

        /// <summary>기동(회전) 감도 — 바꾸면 바로 적용, rememberManeuverSensitivity면 저장.</summary>
        public ManeuverSensitivity Sensitivity
        {
            get => maneuverSensitivity.Clamped();
            set
            {
                var v = value.Clamped();
                if (v.Equals(maneuverSensitivity)) return;
                maneuverSensitivity = v;
                if (settings != null && settings.rememberManeuverSensitivity) v.Save();
                SensitivityChanged?.Invoke(v);
            }
        }

        /// <summary>감도를 settings 기본값으로 (저장된 값도 지움).</summary>
        public void ResetSensitivity()
        {
            ManeuverSensitivity.DeleteSaved();
            maneuverSensitivity = (settings != null ? settings.maneuverSensitivity : ManeuverSensitivity.Default).Clamped();
            SensitivityChanged?.Invoke(maneuverSensitivity);
        }

        public event Action<ManeuverSensitivity> SensitivityChanged;

        public PilotCommand Current { get; private set; }

        /// <summary>마지막으로 의미 있는 입력을 준 장치 이름 ("none" = 아직 없음).</summary>
        public string ActiveSource { get; private set; } = "none";

        /// <summary>마지막으로 조종 입력(축 또는 버튼)이 있던 시각 (Time.time).</summary>
        public float LastActiveTime { get; private set; }

        /// <summary>조종사가 입력을 안 한 지 몇 초 — L4(조종사 무반응) 판정용.</summary>
        public float SecondsSinceInput => Time.time - LastActiveTime;

        public KeyboardMouseSource KeyboardMouse { get; private set; }
        public HotasDuoSource Hotas { get; private set; }
        public XRControllerSource XR { get; private set; }
        public IReadOnlyList<IPilotInputSource> Sources => sources;

        /// <summary>UI 패널이 열려 있을 때 true로 두면 클릭으로 커서를 잡지 않는다.</summary>
        public bool InputLocked
        {
            get => KeyboardMouse != null && KeyboardMouse.InputLocked;
            set { if (KeyboardMouse != null) KeyboardMouse.InputLocked = value; }
        }

        /// <summary>
        /// true면 조종 명령을 전부 0으로 내보냄 (HOSAS 바인딩 메뉴가 열려 있는 동안 — 클릭 · 스틱 입력이 비행에 새지 않게).
        /// 장치는 계속 읽으므로 손 지정 같은 처리는 돈다.
        /// </summary>
        public bool Suspended { get; set; }

        public event Action<PilotCommand> CommandUpdated;
        public event Action<string> ActiveSourceChanged;

        readonly List<IPilotInputSource> sources = new List<IPilotInputSource>();
        bool ownsSettings;

        void Awake()
        {
            if (settings == null)
            {
                settings = ScriptableObject.CreateInstance<PilotInputSettings>();
                ownsSettings = true;
            }
            maneuverSensitivity = settings.maneuverSensitivity.Clamped();
            if (settings.rememberManeuverSensitivity && ManeuverSensitivity.TryLoad(out var saved)) maneuverSensitivity = saved;
            if (settings.enableKeyboardMouse) sources.Add(KeyboardMouse = new KeyboardMouseSource(settings));
            if (settings.enableHotas) sources.Add(Hotas = new HotasDuoSource(settings));
            if (settings.enableXR) sources.Add(XR = new XRControllerSource(settings));
            LastActiveTime = Time.time;
        }

        /// <summary>실행 중 Inspector에서 감도를 바꾸면 바로 적용 · 저장 (F1 메뉴 슬라이더도 따라감).</summary>
        void OnValidate()
        {
            maneuverSensitivity = maneuverSensitivity.Clamped();
            if (!Application.isPlaying) return;
            if (settings != null && settings.rememberManeuverSensitivity) maneuverSensitivity.Save();
            SensitivityChanged?.Invoke(maneuverSensitivity);
        }

        void OnEnable()
        {
            foreach (var src in sources) src.Enable();
        }

        void OnDisable()
        {
            foreach (var src in sources) src.Disable();
            Current = default;
        }

        void OnDestroy()
        {
            foreach (var src in sources) src.Dispose();
            sources.Clear();
            if (ownsSettings) Destroy(settings);
        }

        void Update()
        {
            float dt = Time.unscaledDeltaTime;
            var total = new PilotCommand();
            float best = 0f;
            string bestName = null;

            foreach (var src in sources)
            {
                if (!src.IsConnected) continue;
                var c = new PilotCommand();
                src.Read(ref c, dt);

                float mag = c.ControlMagnitude;
                bool active = mag > settings.activityThreshold || c.AnyHeld || c.AnyOneShot;
                if (active && (bestName == null || mag > best))
                {
                    best = mag;
                    bestName = src.Name;
                }
                PilotCommand.Merge(ref total, c);
            }

            total.ClampAxes();
            maneuverSensitivity.Apply(ref total);   // 기동 감도 (회전 축만)
            if (Suspended)
            {
                total = default;
                bestName = null;
            }
            Current = total;

            if (bestName != null)
            {
                LastActiveTime = Time.time;
                if (bestName != ActiveSource)
                {
                    ActiveSource = bestName;
                    ActiveSourceChanged?.Invoke(bestName);
                }
            }
            CommandUpdated?.Invoke(total);
        }
    }
}
