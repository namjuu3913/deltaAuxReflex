using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.XR;

namespace DeltaAux.Input
{
    /// <summary>
    /// VR 컨트롤러 (OpenXR — Quest Touch / Index / Vive 등). 제조사와 무관하게
    /// usage 이름({Primary2DAxis}, {TriggerButton} …)으로 바인딩한다.
    ///
    ///   오른 스틱: pitch(앞으로 = 기수 내림) / yaw
    ///   왼 스틱:   sway / surge — 왼 그립을 쥐고 있으면 roll / heave
    ///   오른 트리거 사격 · 오른 그립 락온(쥐고 있기) · A 미사일 · B AI 우선순위
    ///   왼 트리거 부스트 · X 다음 무기 · Y 재장전 · 왼 스틱 클릭 시선 조준(누르고 있기)
    ///   오른 스틱 클릭 디버그
    /// 버튼이 부족한 건 알려진 한계 — 본격 조종은 HOTAS, VR 컨트롤러는 보조로 본다.
    /// 버튼 배치는 keybindings.json의 "xr" 열 (KeyBindings) — 스틱 축은 고정.
    /// </summary>
    public sealed class XRControllerSource : IPilotInputSource
    {
        readonly PilotInputSettings s;
        readonly InputActionMap map;
        readonly InputAction rStick, lStick;
        readonly InputAction shoot, lockOn, fireMissile, aiPriority, toggleDebug, boost, weaponNext, reload, gazeAim, stickAlt;
        readonly InputAction w1, w2, w3, w4, chaff, flare, speedUp, speedDown;

        public string Name => "VR Controllers";
        public bool IsConnected => XRController.leftHand != null || XRController.rightHand != null;

        public XRControllerSource(PilotInputSettings settings)
        {
            s = settings;
            map = new InputActionMap("XRControllers");

            rStick = map.AddAction("RightStick", InputActionType.Value, "<XRController>{RightHand}/{Primary2DAxis}");
            lStick = map.AddAction("LeftStick", InputActionType.Value, "<XRController>{LeftHand}/{Primary2DAxis}");
            shoot = Btn(KeyBindings.Shoot);
            lockOn = Btn(KeyBindings.LockOn);
            fireMissile = Btn(KeyBindings.FireMissile);
            aiPriority = Btn(KeyBindings.AiPriority);
            toggleDebug = Btn(KeyBindings.ToggleDebug);
            boost = Btn(KeyBindings.Boost);
            weaponNext = Btn(KeyBindings.WeaponNext);
            reload = Btn(KeyBindings.Reload);
            gazeAim = Btn(KeyBindings.GazeAim);
            stickAlt = Btn(KeyBindings.XrStickAlt);
            w1 = Btn(KeyBindings.Weapon1);
            w2 = Btn(KeyBindings.Weapon2);
            w3 = Btn(KeyBindings.Weapon3);
            w4 = Btn(KeyBindings.WeaponCannon);
            chaff = Btn(KeyBindings.Chaff);
            flare = Btn(KeyBindings.Flare);
            speedUp = Btn(KeyBindings.SpeedUp);
            speedDown = Btn(KeyBindings.SpeedDown);
        }

        InputAction Btn(string action)
        {
            var a = map.AddAction(action, InputActionType.Button);
            foreach (var p in KeyBindings.XrPaths(action)) a.AddBinding(p);
            return a;
        }

        public void Enable() => map.Enable();
        public void Disable() => map.Disable();
        public void Dispose() => map.Dispose();

        public void Read(ref PilotCommand cmd, float dt)
        {
            float dz = s.xrDeadzone, ex = s.xrExpo;
            Vector2 r = rStick.ReadValue<Vector2>();
            Vector2 l = lStick.ReadValue<Vector2>();

            cmd.pitch = PilotCommand.Shape(s.xrAviationPitch ? -r.y : r.y, dz, ex);
            cmd.yaw = PilotCommand.Shape(r.x, dz, ex);

            if (stickAlt.IsPressed())
            {
                cmd.roll = PilotCommand.Shape(l.x, dz, ex);
                cmd.heave = PilotCommand.Shape(l.y, dz, ex);
            }
            else
            {
                cmd.sway = PilotCommand.Shape(l.x, dz, ex);
                cmd.surge = PilotCommand.Shape(l.y, dz, ex);
            }

            cmd.shoot = shoot.IsPressed();
            cmd.lockOn = lockOn.IsPressed();
            cmd.fireMissile = fireMissile.WasPressedThisFrame();
            cmd.aiPriority = aiPriority.WasPressedThisFrame();
            cmd.toggleDebug = toggleDebug.WasPressedThisFrame();

            cmd.boost = boost.IsPressed();
            cmd.weaponCycle = weaponNext.WasPressedThisFrame() ? 1 : 0;
            cmd.reload = reload.WasPressedThisFrame();
            cmd.gazeAim = gazeAim.IsPressed();
            cmd.chaff = chaff.WasPressedThisFrame();
            cmd.flare = flare.WasPressedThisFrame();
            if (w1.WasPressedThisFrame()) cmd.weaponSelect = PilotWeapon.Gun;
            else if (w2.WasPressedThisFrame()) cmd.weaponSelect = PilotWeapon.Rifle;
            else if (w3.WasPressedThisFrame()) cmd.weaponSelect = PilotWeapon.Missile;
            else if (w4.WasPressedThisFrame()) cmd.weaponSelect = PilotWeapon.Cannon;
            if (speedUp.WasPressedThisFrame()) cmd.speedLimitStep += 1;
            if (speedDown.WasPressedThisFrame()) cmd.speedLimitStep -= 1;
        }
    }
}
