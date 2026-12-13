using UnityEngine;
using UnityEngine.InputSystem;

namespace DeltaAux.Input
{
    /// <summary>
    /// 키보드 + 마우스. Godot player.gd의 키 배치와 동작을 그대로 옮김.
    ///   마우스 이동 → 가상 스틱 (누적 후 중앙 복귀) → pitch / yaw
    ///   Q/E 롤 · A/D 좌우 · Space/Ctrl 상하 · W/S 전후 · Shift 부스트
    ///   좌클릭 사격 · 우클릭 락온 · 휠 클릭/F 미사일 · 휠 속력 제한
    ///   마우스 뒤 버튼/T AI 우선순위 · 앞 버튼/Alt 시선 조준
    ///   1~3 무기 · R 재장전 · Tab 디버그 · F1~F3 Bio 목업
    ///   Esc 커서 해제 · 클릭하면 다시 잡음
    /// 키 경로는 물리 키 위치 기준이라 한/영·자판 배열과 무관하다.
    /// 배치는 keybindings.json (KeyBindings)에서 바꾼다 — 위는 기본값.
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

        /// <summary>UI 패널이 열려 있으면 true — 클릭해도 커서를 다시 잡지 않는다.</summary>
        public bool InputLocked { get; set; }

        /// <summary>
        /// 커서 모드 (미사일 무장 + Alt 등): 커서를 화면 중앙에 띄우고 마우스 조종 · 버튼 입력을 멈춤.
        /// 끄면 커서를 다시 잡는다. 클릭은 사용하는 쪽이 Mouse.current로 직접 읽는다.
        /// </summary>
        public bool CursorMode { get; set; }
        bool cursorModeApplied;

        public bool CursorCaptured => Cursor.lockState == CursorLockMode.Locked;

        /// <summary>현재 가상 스틱 위치 (HUD 표시용).</summary>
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
            anyClick = map.AddAction("AnyClick", InputActionType.Button);   // 커서 다시 잡기 (고정)
            foreach (var p in new[] { "<Mouse>/leftButton", "<Mouse>/rightButton", "<Mouse>/middleButton" }) anyClick.AddBinding(p);
        }

        /// <summary>키 두 묶음(음 · 양) → -1..1 축. 묶음마다 여러 키 가능.</summary>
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
            // 커서 모드 진입/해제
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

            // Esc: 커서 해제 / 클릭: 다시 잡기 (그 클릭은 사격으로 쓰지 않음). 커서 모드 중에는 둘 다 안 함.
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

            // 마우스 가상 스틱 (Unity 마우스 delta는 위쪽이 + 라 Godot처럼 뒤집을 필요 없음)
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

            // 키보드 이동은 커서 상태와 무관 (Godot과 동일)
            cmd.roll = roll.ReadValue<float>();
            cmd.sway = sway.ReadValue<float>();
            cmd.heave = heave.ReadValue<float>();
            cmd.surge = surge.ReadValue<float>();
            cmd.boost = boost.IsPressed();

            // 마우스 버튼 계열은 조종 중(커서 잡힘)일 때만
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
