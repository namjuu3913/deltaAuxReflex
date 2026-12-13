using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.XR;

namespace DeltaAux.Input
{
    /// <summary>
    /// VR controllers (OpenXR — Quest Touch / Index / Vive etc.). Bound by usage names
    /// ({Primary2DAxis}, {TriggerButton} …) regardless of manufacturer.
    ///
    ///   right stick: pitch (forward = nose down) / yaw
    ///   left stick:  sway / surge — roll / heave while holding the left grip
    ///   right trigger fire · right grip lock-on (hold) · A missile · B AI priority
    ///   left trigger boost · X next weapon · Y reload · left stick click gaze aim (hold)
    ///   right stick click debug
    /// Too few buttons is a known limitation — HOTAS is the real control scheme; VR controllers are secondary.
    /// Button layout comes from the "xr" column of keybindings.json (KeyBindings) — stick axes are fixed.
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
