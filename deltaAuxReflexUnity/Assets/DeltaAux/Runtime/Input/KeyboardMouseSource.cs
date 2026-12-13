using UnityEngine;
using UnityEngine.InputSystem;

namespace DeltaAux.Input
{
    /// <summary>
    /// Keyboard + mouse. Ports the key layout and behavior of Godot player.gd as-is.
    ///   mouse movement → virtual stick (accumulates, returns to center) → pitch / yaw
    ///   Q/E roll · A/D left/right · Space/Ctrl up/down · W/S forward/back · Shift boost
    ///   left click fire · right click lock-on · wheel click/F missile · wheel speed limit
    ///   mouse back button/T AI priority · forward button/Alt gaze aim
    ///   1~3 weapons · R reload · Tab debug · F1~F3 Bio mock
    ///   Esc releases the cursor · click to capture again
    /// Key paths use physical key positions, so they are independent of IME language · keyboard layout.
    /// Change the layout in keybindings.json (KeyBindings) — the above are defaults.
    /// </summary>
    public sealed class KeyboardMouseSource : IPilotInputSource
    {
        readonly PilotInputSettings s;
        readonly InputActionMap map;
        readonly InputAction look, scroll, roll, sway, heave, surge;
        readonly InputAction boost, shoot, lockOn, gazeAim, fireMissile, aiPriority, reload, toggleDebug;
        readonly InputAction w1, w2, w3, w4, wNext, speedUp, speedDown, chaff, flare, mockCalm, mockFocus, mockPanic, cancel, anyClick;
        readonly InputAction modeCycle, modeCruise, modeNormal, modeExtreme, modeBarebone, layerUp, layerDown;

        Vector2 stick;

        /// <summary>True while a UI panel is open — clicks do not recapture the cursor.</summary>
        public bool InputLocked { get; set; }

        /// <summary>
        /// Cursor mode (missiles armed + Alt etc.): shows the cursor at screen center and pauses mouse steering · button input.
        /// Turning it off recaptures the cursor. Clicks are read directly from Mouse.current by the user.
        /// </summary>
        public bool CursorMode { get; set; }
        bool cursorModeApplied;

        public bool CursorCaptured => Cursor.lockState == CursorLockMode.Locked;

        /// <summary>Current virtual stick position (for HUD display).</summary>
        public Vector2 VirtualStick => stick;

        public string Name => "Keyboard+Mouse";
        public bool IsConnected => Keyboard.current != null || Mouse.current != null;

        public KeyboardMouseSource(PilotInputSettings settings)
        {
            s = settings;
            map = new InputActionMap("KeyboardMouse");

            look = map.AddAction("Look", InputActionType.Value, "<Mouse>/delta");
            scroll = map.AddAction("Scroll", InputActionType.Value, "<Mouse>/scroll/y");
            roll = Axis("Roll", KeyBindings.RollLeft, KeyBindings.RollRight);
            sway = Axis("Sway", KeyBindings.StrafeLeft, KeyBindings.StrafeRight);
            heave = Axis("Heave", KeyBindings.Down, KeyBindings.Up);
            surge = Axis("Surge", KeyBindings.Backward, KeyBindings.Forward);

            boost = Button(KeyBindings.Boost);
            shoot = Button(KeyBindings.Shoot);
            lockOn = Button(KeyBindings.LockOn);
            gazeAim = Button(KeyBindings.GazeAim);
            fireMissile = Button(KeyBindings.FireMissile);
            aiPriority = Button(KeyBindings.AiPriority);
            reload = Button(KeyBindings.Reload);
            toggleDebug = Button(KeyBindings.ToggleDebug);
            w1 = Button(KeyBindings.Weapon1);
            w2 = Button(KeyBindings.Weapon2);
            w3 = Button(KeyBindings.Weapon3);
            w4 = Button(KeyBindings.WeaponCannon);
            wNext = Button(KeyBindings.WeaponNext);
            speedUp = Button(KeyBindings.SpeedUp);
            speedDown = Button(KeyBindings.SpeedDown);
            chaff = Button(KeyBindings.Chaff);
            flare = Button(KeyBindings.Flare);
            mockCalm = Button(KeyBindings.MockCalm);
            mockFocus = Button(KeyBindings.MockFocus);
            mockPanic = Button(KeyBindings.MockPanic);
            cancel = Button(KeyBindings.ReleaseCursor);
            modeCycle = Button(KeyBindings.FbwModeCycle);
            modeCruise = Button(KeyBindings.FbwModeCruise);
            modeNormal = Button(KeyBindings.FbwModeNormal);
            modeExtreme = Button(KeyBindings.FbwModeExtreme);
            modeBarebone = Button(KeyBindings.FbwModeBarebone);
            layerUp = Button(KeyBindings.FbwLayerUp);
            layerDown = Button(KeyBindings.FbwLayerDown);
            anyClick = map.AddAction("AnyClick", InputActionType.Button);   // recapture the cursor (fixed)
            foreach (var p in new[] { "<Mouse>/leftButton", "<Mouse>/rightButton", "<Mouse>/middleButton" }) anyClick.AddBinding(p);
        }

        /// <summary>Two key groups (negative · positive) → -1..1 axis. Each group can have several keys.</summary>
        InputAction Axis(string name, string negativeAction, string positiveAction)
        {
            var a = map.AddAction(name, InputActionType.Value);
            var c = a.AddCompositeBinding("1DAxis");
            foreach (var p in KeyBindings.KeyboardPaths(negativeAction)) c.With("Negative", p);
            foreach (var p in KeyBindings.KeyboardPaths(positiveAction)) c.With("Positive", p);
            return a;
        }

        InputAction Button(string action)
        {
            var a = map.AddAction(action, InputActionType.Button);
            foreach (var p in KeyBindings.KeyboardPaths(action)) a.AddBinding(p);
            return a;
        }

        public void Enable() => map.Enable();
        public void Disable() => map.Disable();
        public void Dispose() => map.Dispose();

        public void Read(ref PilotCommand cmd, float dt)
        {
            // enter/exit cursor mode
            if (CursorMode && !cursorModeApplied)
            {
                cursorModeApplied = true;
                Cursor.lockState = CursorLockMode.None;
                Cursor.visible = true;
                Mouse.current?.WarpCursorPosition(new Vector2(Screen.width * 0.5f, Screen.height * 0.5f));
                stick = Vector2.zero;
            }
            else if (!CursorMode && cursorModeApplied)
            {
                cursorModeApplied = false;
                Cursor.lockState = CursorLockMode.Locked;
                Cursor.visible = false;
            }

            // Esc: release the cursor / click: recapture (that click is not used as fire). Neither happens in cursor mode.
            bool justCaptured = false;
            if (!CursorMode && cancel.WasPressedThisFrame())
            {
                Cursor.lockState = CursorLockMode.None;
                Cursor.visible = true;
            }
            else if (!CursorMode && !CursorCaptured && !InputLocked && anyClick.WasPressedThisFrame())
            {
                Cursor.lockState = CursorLockMode.Locked;
                Cursor.visible = false;
                justCaptured = true;
            }
            bool flying = CursorCaptured && !justCaptured && !CursorMode;

            // mouse virtual stick (Unity mouse delta is + upward, so no need to flip like Godot)
            if (flying)
            {
                Vector2 d = look.ReadValue<Vector2>();
                if (s.invertMouseY) d.y = -d.y;
                stick = Vector2.ClampMagnitude(stick + d * s.mouseSensitivity, 1f);
            }
            Vector2 st = stick.magnitude > s.mouseDeadzone ? stick : Vector2.zero;
            cmd.pitch = st.y;
            cmd.yaw = st.x;
            if (s.stickRecenterSpeed > 0f)
                stick = Vector2.Lerp(stick, Vector2.zero, 1f - Mathf.Exp(-s.stickRecenterSpeed * dt));
            if (!flying) stick = Vector2.zero;

            // keyboard translation is independent of cursor state (same as Godot)
            cmd.roll = roll.ReadValue<float>();
            cmd.sway = sway.ReadValue<float>();
            cmd.heave = heave.ReadValue<float>();
            cmd.surge = surge.ReadValue<float>();
            cmd.boost = boost.IsPressed();

            // mouse buttons only while flying (cursor captured)
            if (flying)
            {
                cmd.shoot = shoot.IsPressed();
                cmd.lockOn = lockOn.IsPressed();
                cmd.fireMissile = fireMissile.WasPressedThisFrame();
                cmd.aiPriority = aiPriority.WasPressedThisFrame();
                float sc = scroll.ReadValue<float>();
                cmd.speedLimitStep = sc > 0f ? 1 : sc < 0f ? -1 : 0;
                if (speedUp.WasPressedThisFrame()) cmd.speedLimitStep += 1;
                if (speedDown.WasPressedThisFrame()) cmd.speedLimitStep -= 1;
            }
            cmd.gazeAim = gazeAim.IsPressed();

            cmd.reload = reload.WasPressedThisFrame();
            cmd.toggleDebug = toggleDebug.WasPressedThisFrame();
            if (w1.WasPressedThisFrame()) cmd.weaponSelect = PilotWeapon.Gun;
            else if (w2.WasPressedThisFrame()) cmd.weaponSelect = PilotWeapon.Rifle;
            else if (w3.WasPressedThisFrame()) cmd.weaponSelect = PilotWeapon.Missile;
            else if (w4.WasPressedThisFrame()) cmd.weaponSelect = PilotWeapon.Cannon;
            if (wNext.WasPressedThisFrame()) cmd.weaponCycle += 1;
            cmd.chaff |= chaff.WasPressedThisFrame();
            cmd.flare |= flare.WasPressedThisFrame();

            if (modeCruise.WasPressedThisFrame()) cmd.fbwModeSelect = 1;
            else if (modeNormal.WasPressedThisFrame()) cmd.fbwModeSelect = 2;
            else if (modeExtreme.WasPressedThisFrame()) cmd.fbwModeSelect = 3;
            else if (modeBarebone.WasPressedThisFrame()) cmd.fbwModeSelect = 4;
            cmd.fbwModeCycle |= modeCycle.WasPressedThisFrame();
            if (layerUp.WasPressedThisFrame()) cmd.fbwLayerStep += 1;
            if (layerDown.WasPressedThisFrame()) cmd.fbwLayerStep -= 1;

            if (mockCalm.WasPressedThisFrame()) cmd.bioMock = BioMock.Calm;
            else if (mockFocus.WasPressedThisFrame()) cmd.bioMock = BioMock.Focus;
            else if (mockPanic.WasPressedThisFrame()) cmd.bioMock = BioMock.Panic;
        }
    }
}
