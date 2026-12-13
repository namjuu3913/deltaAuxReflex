using UnityEngine;

namespace DeltaAux.Input
{
    public enum PilotWeapon { None = 0, Gun = 1, Rifle = 2, Missile = 3, Cannon = 4 }

    public enum BioMock { None, Calm, Focus, Panic }

    /// <summary>
    /// 한 프레임의 조종사 입력. 장치(키보드·마우스 / HOTAS / VR)와 무관한 공통 형식.
    /// Godot player.gd의 액션과 1:1로 대응한다.
    ///
    /// 축은 모두 -1..1이고 + 방향은 "의미" 기준이다 (엔진 좌표계와 무관):
    ///   pitch + = 기수 올림, yaw + = 우선회, roll + = 우측 롤,
    ///   sway + = 오른쪽 이동, heave + = 위로, surge + = 전진.
    /// 비행 모델이 이 값을 자기 좌표계로 바꾼다.
    /// </summary>
    public struct PilotCommand
    {
        // ── 연속 축 ──
        public float pitch, yaw, roll;
        public float sway, heave, surge;

        // ── 누르고 있는 동안 유지 ──
        public bool boost;      // Shift
        public bool shoot;      // 좌클릭
        public bool lockOn;     // 우클릭
        public bool gazeAim;    // 마우스 앞 버튼 / Alt

        // ── 이번 프레임에만 true (one-shot) ──
        public bool fireMissile;  // F / 휠 클릭
        public bool aiPriority;   // 마우스 뒤 버튼 / T
        public bool reload;       // R
        public bool toggleDebug;  // Tab
        public PilotWeapon weaponSelect;  // 1~4
        public int weaponCycle;           // +1 다음 무기 (VR / HOTAS용)
        public int speedLimitStep;        // 휠 위 +1 / 아래 -1
        public BioMock bioMock;           // F1~F3
        public bool chaff, flare;         // C / X (기만체 투하, one-shot)
        public int fbwModeSelect;         // FBW 모드 직접 선택: 0 없음, 1 Cruise · 2 Normal · 3 Extreme · 4 Barebone
        public bool fbwModeCycle;         // FBW 모드 순환 (M)
        public int fbwLayerStep;          // 보조 레이어 +1 (L1→L2→L3) / -1 (PageUp / PageDown)

        // ── 절대값 속력 제한 (HOTAS 스로틀 슬라이더). hasSpeedLimitAxis일 때만 유효, 0..1 ──
        public float speedLimitAxis;
        public bool hasSpeedLimitAxis;

        // ── 조이스틱 베이스 쓰로틀 슬라이더 원시 값 (-1..1, 반전 전). Cruise 쓰로틀용 — FbwModeController가 정규화 · 반전 ──
        public float throttleSliderRaw;
        public bool hasThrottleSlider;

        public Vector3 Rotation => new Vector3(pitch, yaw, roll);
        public Vector3 Translation => new Vector3(sway, heave, surge);

        /// <summary>6축 중 가장 큰 절대값 — 조종사 무반응(L4) 판정용.</summary>
        public float ControlMagnitude =>
            Mathf.Max(Mathf.Max(Mathf.Abs(pitch), Mathf.Abs(yaw), Mathf.Abs(roll)),
                      Mathf.Max(Mathf.Abs(sway), Mathf.Abs(heave), Mathf.Abs(surge)));

        public bool AnyHeld => boost || shoot || lockOn || gazeAim;

        public bool AnyOneShot => fireMissile || aiPriority || reload || toggleDebug
                                  || weaponSelect != PilotWeapon.None || weaponCycle != 0
                                  || speedLimitStep != 0 || bioMock != BioMock.None || chaff || flare
                                  || fbwModeSelect != 0 || fbwModeCycle || fbwLayerStep != 0;

        /// <summary>여러 장치 입력 합치기: 축은 더하고(나중에 Clamp), 버튼은 OR.</summary>
        public static void Merge(ref PilotCommand acc, in PilotCommand s)
        {
            acc.pitch += s.pitch; acc.yaw += s.yaw; acc.roll += s.roll;
            acc.sway += s.sway; acc.heave += s.heave; acc.surge += s.surge;

            acc.boost |= s.boost; acc.shoot |= s.shoot;
            acc.lockOn |= s.lockOn; acc.gazeAim |= s.gazeAim;

            acc.fireMissile |= s.fireMissile; acc.aiPriority |= s.aiPriority;
            acc.reload |= s.reload; acc.toggleDebug |= s.toggleDebug;
            if (s.weaponSelect != PilotWeapon.None) acc.weaponSelect = s.weaponSelect;
            acc.weaponCycle += s.weaponCycle;
            acc.speedLimitStep += s.speedLimitStep;
            if (s.bioMock != BioMock.None) acc.bioMock = s.bioMock;
            acc.chaff |= s.chaff; acc.flare |= s.flare;
            if (s.fbwModeSelect != 0) acc.fbwModeSelect = s.fbwModeSelect;
            acc.fbwModeCycle |= s.fbwModeCycle;
            acc.fbwLayerStep += s.fbwLayerStep;

            if (s.hasThrottleSlider)
            {
                acc.throttleSliderRaw = s.throttleSliderRaw;
                acc.hasThrottleSlider = true;
            }
            if (s.hasSpeedLimitAxis)
            {
                acc.speedLimitAxis = s.speedLimitAxis;
                acc.hasSpeedLimitAxis = true;
            }
        }

        public void ClampAxes()
        {
            pitch = Mathf.Clamp(pitch, -1f, 1f); yaw = Mathf.Clamp(yaw, -1f, 1f); roll = Mathf.Clamp(roll, -1f, 1f);
            sway = Mathf.Clamp(sway, -1f, 1f); heave = Mathf.Clamp(heave, -1f, 1f); surge = Mathf.Clamp(surge, -1f, 1f);
        }

        /// <summary>데드존(남은 구간을 0..1로 다시 펼침) + expo 커브. expo 0 = 직선, 1 = 3제곱.</summary>
        public static float Shape(float v, float deadzone, float expo)
        {
            float a = Mathf.Abs(v);
            if (a <= deadzone) return 0f;
            a = Mathf.Clamp01((a - deadzone) / (1f - deadzone));
            a = (1f - expo) * a + expo * a * a * a;
            return Mathf.Sign(v) * a;
        }
    }
}
