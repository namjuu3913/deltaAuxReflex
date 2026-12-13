using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;

namespace DeltaAux.Input
{
    /// <summary>
    /// Thrustmaster T.16000M FCS Space Sim Duo (2 sticks) or 1~2 generic HID joysticks — HOSAS.
    ///
    /// Which joysticks are used: many other devices report as joysticks (keyboard receivers · pedal vibration devices, etc.), so
    ///   · only devices whose name matches PilotInputSettings.hotasAllowProducts (default T.16000M · Thrustmaster) are used automatically
    ///   · other devices are allowed by pressing one of their buttons during hand assignment (F1 menu [Assign left/right stick] or F9) — saved
    ///
    /// Left / right hand: two identical models may not be distinguishable by device info, so
    ///   · the assigned device's ID (serial) + its connection order among the same ID (deviceId rank) are saved to hosas_bindings.json
    ///     (kept across runs if plugged into the same USB ports. Reassign if left/right get swapped)
    ///   · the assigned devices get Input System usage tags LeftHand / RightHand, and all HOSAS action bindings
    ///     include the hand like "&lt;Joystick&gt;{RightHand}/..." → left-hand input never mixes into right-hand actions even with identical models
    ///   · without an assignment, the first in connection order = right hand. With one stick, it is the right hand (rotation).
    ///
    /// Axis · button layout lives in HosasBindings (click rebinding via the in-game F1 menu, Invert). Defaults come from the PilotInputSettings axis layout +
    /// the keybindings.json "hotas" column. Each axis reads 0 until it moves once from its initial value (guards against axes that report values while idle).
    /// </summary>
    public sealed class HotasDuoSource : IPilotInputSource
    {
        internal const string RightIdPref = "DeltaAux.Hotas.RightStickId";
        const string AcceptedPref = "DeltaAux.Hotas.AcceptedIds";
        internal const string RightRankPref = "DeltaAux.Hotas.RightRank";

        readonly PilotInputSettings s;
        StickReader right, left;
        HosasHand? pairing;

        public string Name => "HOTAS";
        public bool IsConnected => right != null || pairing != null;
        public StickReader Right => right;
        public StickReader Left => left;
        /// <summary>Waiting for hand assignment (confirmed by pressing any button on that hand's stick).</summary>
        public bool Identifying => pairing != null;
        public HosasHand? Pairing => pairing;

        /// <summary>Hand assignment finished (hand, device).</summary>
        public event Action<HosasHand, InputDevice> HandAssigned;

        public HotasDuoSource(PilotInputSettings settings)
        {
            s = settings;
        }

        public void Enable()
        {
            HosasBindings.Initialize(s);
            HosasBindings.Changed += OnBindingsChanged;
            InputSystem.onDeviceChange += OnDeviceChange;
            Reassign();
            HosasBindings.Map.Enable();
        }

        public void Disable()
        {
            InputSystem.onDeviceChange -= OnDeviceChange;
            HosasBindings.Changed -= OnBindingsChanged;
            if (!HosasBindings.IsRebinding) HosasBindings.Map.Disable();
        }

        public void Dispose() => Disable();

        /// <summary>Legacy F9: makes the joystick whose button is pressed next the right hand.</summary>
        public void BeginIdentify() => BeginPairing(HosasHand.Right);

        /// <summary>Assigns the joystick whose button is pressed next to that hand (all connected joysticks — including devices outside the allow list).</summary>
        public void BeginPairing(HosasHand hand) => pairing = hand;

        public void CancelPairing() => pairing = null;

        /// <summary>Clears the saved left/right assignment and the allow list.</summary>
        public void ClearIdentity()
        {
            PlayerPrefsSafe.Delete(RightIdPref);
            PlayerPrefsSafe.Delete(AcceptedPref);
            PlayerPrefsSafe.Delete(RightRankPref);
            HosasBindings.ClearHands();
            Reassign();
        }

        /// <summary>Whether the device is allowed automatically (by name) or via hand assignment.</summary>
        public bool IsEligible(InputDevice j)
        {
            string name = $"{j.description.manufacturer} {j.description.product} {j.displayName}";
            if (s.hotasAllowProducts != null)
                foreach (var p in s.hotasAllowProducts)
                    if (!string.IsNullOrEmpty(p) && name.IndexOf(p, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return Array.IndexOf(AcceptedIds(), StableId(j)) >= 0;
        }

        static string[] AcceptedIds() => PlayerPrefsSafe.GetString(AcceptedPref).Split('\n');

        static void Accept(InputDevice j)
        {
            string id = StableId(j);
            if (Array.IndexOf(AcceptedIds(), id) >= 0) return;
            string cur = PlayerPrefsSafe.GetString(AcceptedPref);
            PlayerPrefsSafe.SetString(AcceptedPref, string.IsNullOrEmpty(cur) ? id : cur + "\n" + id);
        }

        void OnDeviceChange(InputDevice d, InputDeviceChange change)
        {
            if (d is Joystick && change is InputDeviceChange.Added or InputDeviceChange.Removed
                    or InputDeviceChange.Reconnected or InputDeviceChange.Disconnected)
                Reassign();
        }

        void OnBindingsChanged()
        {
            guards.Clear();   // re-arm idle-value guards when bindings change
        }

        /// <summary>Device → hand assignment · save (can also be called directly from UI · tests).</summary>
        public void AssignHand(InputDevice j, HosasHand hand)
        {
            Accept(j);
            HosasBindings.SetHand(hand, StableId(j), RankOf(j));
            if (hand == HosasHand.Right)
            {
                PlayerPrefsSafe.SetString(RightIdPref, StableId(j));       // keep the legacy save location in sync too
                PlayerPrefsSafe.SetString(RightRankPref, RankOf(j).ToString());
            }
            Reassign();
            Debug.Log($"[HOTAS] {(hand == HosasHand.Right ? "Right" : "Left")} stick assigned: {Describe(j)} ({StableId(j)}, #{RankOf(j) + 1} among the same ID)");
            HandAssigned?.Invoke(hand, j);
        }

        void Reassign()
        {
            var sticks = new List<Joystick>();
            foreach (var j in Joystick.all)
                if (j.added && j.enabled && IsEligible(j)) sticks.Add(j);

            right = left = null;
            foreach (var j in Joystick.all) SetHandUsage(j, null);
            if (sticks.Count == 0) return;

            sticks.Sort((a, b) => a.deviceId.CompareTo(b.deviceId));   // connection order
            int ri = Find(sticks, HosasBindings.RightId, HosasBindings.RightRank);
            int li = Find(sticks, HosasBindings.LeftId, HosasBindings.LeftRank);
            if (li == ri) li = -1;
            if (sticks.Count == 1) { ri = 0; li = -1; }   // one stick = right hand (rotation)
            if (ri < 0) ri = FirstOther(sticks.Count, li);    // no right-hand assignment: the first stick that isn't the left
            if (li < 0 && sticks.Count > 1) li = FirstOther(sticks.Count, ri);

            right = new StickReader(sticks[ri]);
            SetHandUsage(sticks[ri], HosasBindings.RightUsage);
            if (li >= 0 && li != ri)
            {
                left = new StickReader(sticks[li]);
                SetHandUsage(sticks[li], HosasBindings.LeftUsage);
            }
            guards.Clear();
            Debug.Log($"[HOTAS] Right = {Describe(right.Device)}" + (left != null ? $", Left = {Describe(left.Device)}" : " (1 stick)")
                      + (left != null && SameId(right.Device, left.Device) ? "  — both sticks share an ID: told apart by connection order, assign in the F1 menu if left/right are swapped" : ""));
        }

        static int FirstOther(int count, int not)
        {
            for (int i = 0; i < count; i++) if (i != not) return i;
            return 0;
        }

        static void SetHandUsage(InputDevice d, string usage)
        {
            if (usage == null)
            {
                if (HosasBindings.HandOf(d) != null) InputSystem.SetDeviceUsage(d, (string)null);
            }
            else InputSystem.SetDeviceUsage(d, usage);
        }

        /// <summary>Finds a saved hand (sticks = sorted by connection order). No id · not found = -1.</summary>
        static int Find(IReadOnlyList<Joystick> sticks, string id, int rank)
        {
            if (string.IsNullOrEmpty(id)) return -1;
            int seen = 0, first = -1;
            for (int i = 0; i < sticks.Count; i++)
            {
                if (StableId(sticks[i]) != id) continue;
                if (first < 0) first = i;
                if (seen++ == Mathf.Max(rank, 0)) return i;
            }
            return first;
        }

        /// <summary>
        /// Finds the saved right hand (sticks sorted by connection order). savedId = right-hand ID,
        /// savedRank = position among sticks with the same ID (only meaningful when several sticks share the ID). 0 if not found.
        /// </summary>
        public static int FindRight(IReadOnlyList<InputDevice> sticks, string savedId, string savedRank)
        {
            if (string.IsNullOrEmpty(savedId)) return 0;
            int.TryParse(savedRank, out int rank);
            int seen = 0, first = -1;
            for (int i = 0; i < sticks.Count; i++)
            {
                if (StableId(sticks[i]) != savedId) continue;
                if (first < 0) first = i;
                if (seen++ == rank) return i;
            }
            return first >= 0 ? first : 0;
        }

        /// <summary>Position of d in connection order among sticks with the same ID.</summary>
        static int RankOf(InputDevice d)
        {
            int rank = 0;
            foreach (var j in Joystick.all)
                if (j != d && j.added && StableId(j) == StableId(d) && j.deviceId < d.deviceId) rank++;
            return rank;
        }

        static bool SameId(InputDevice a, InputDevice b) => StableId(a) == StableId(b);

        static string Describe(InputDevice d) => $"{d.displayName} #{d.deviceId}";

        /// <summary>Device ID that stays the same across reconnects · restarts (the serial if available).</summary>
        public static string StableId(InputDevice d)
        {
            var desc = d.description;
            return $"{desc.manufacturer}|{desc.product}|{desc.serial}";
        }

        /// <summary>While waiting for hand assignment, finds and assigns the joystick whose button was pressed. Also called while input is paused (UI).</summary>
        public void UpdatePairing()
        {
            if (pairing == null) return;
            foreach (var j in Joystick.all)
            {
                foreach (var c in j.allControls)
                {
                    if (c is not ButtonControl b || b.synthetic || !b.wasPressedThisFrame) continue;
                    if (b.parent is StickControl) continue;   // stick deflection is not a button
                    var hand = pairing.Value;
                    pairing = null;
                    AssignHand(j, hand);
                    return;
                }
            }
        }

        // idle-value guard: 0 until each action moves more than 0.15 once from its first read value / detects -1..1 slider devices
        sealed class AxisGuard
        {
            public float init = float.NaN;
            public bool moved, signed;
        }
        readonly Dictionary<string, AxisGuard> guards = new Dictionary<string, AxisGuard>();

        bool Guarded(string action, float v, out AxisGuard g)
        {
            if (!guards.TryGetValue(action, out g)) guards[action] = g = new AxisGuard();
            if (g.moved) return true;
            if (float.IsNaN(g.init)) g.init = v;
            else if (Mathf.Abs(v - g.init) > 0.15f) g.moved = true;
            return g.moved;
        }

        /// <summary>Self-centering axis: idle-value guard → Invert → deadzone · expo.</summary>
        float StickAxis(string action)
        {
            float v = HosasBindings.ReadAxis(action);
            if (!Guarded(action, v, out _)) return 0f;
            if (HosasBindings.GetInvert(action)) v = -v;
            return PilotCommand.Shape(v, s.hotasDeadzone, s.hotasExpo);
        }

        /// <summary>Slider axis → -1..1 (0..1 devices are expanded) → Invert. false if it hasn't moved yet.</summary>
        bool SliderAxis(string action, out float v)
        {
            v = HosasBindings.ReadAxis(action);
            if (!Guarded(action, v, out var g)) return false;
            if (v < -0.01f) g.signed = true;
            v = g.signed ? Mathf.Clamp(v, -1f, 1f) : Mathf.Clamp01(v) * 2f - 1f;
            if (HosasBindings.GetInvert(action)) v = -v;
            return true;
        }

        /// <summary>For UI display: the value this axis currently feeds into flight (guard · invert · deadzone applied). Sliders are -1..1.</summary>
        public float PreviewAxis(string action)
        {
            if (HosasBindings.IsSlider(action)) return SliderAxis(action, out float v) ? v : 0f;
            if (action == HosasBindings.Surge && HosasBindings.Throttle == ThrottleMode.ForwardOnlyWithReverse)
                return SliderAxis(action, out float lever) ? HosasBindings.ForwardThrottle(lever, ReverseOn) : 0f;
            return StickAxis(action);
        }

        /// <summary>Reverse state in forward-only throttle mode (reverse button Hold = while pressed, Toggle = press to switch on/off).</summary>
        public bool ReverseOn { get; private set; }

        void UpdateReverse()
        {
            if (HosasBindings.Reverse == ReverseMode.Toggle)
            {
                if (Pressed(KeyBindings.ReverseThrottle)) ReverseOn = !ReverseOn;
            }
            else ReverseOn = Held(KeyBindings.ReverseThrottle);
        }

        /// <summary>Button read — ignores controls captured by the FBW selector menu (the hat while open, the toggle button).</summary>
        static bool Held(string a) => HosasBindings.Held(a) && !HosasBindings.CapturedByRadial(a);
        static bool Pressed(string a) => HosasBindings.Pressed(a) && !HosasBindings.CapturedByRadial(a);

        public void Read(ref PilotCommand cmd, float dt)
        {
            UpdatePairing();
            if (pairing != null || right == null) return;   // input unused during assignment (so the pressed button doesn't leak into firing)

            // ── Axes (HosasBindings: hand-tagged bindings + Invert) ──
            cmd.pitch += StickAxis(HosasBindings.Pitch);
            cmd.roll += StickAxis(HosasBindings.Roll);
            cmd.yaw += StickAxis(HosasBindings.Yaw);
            cmd.sway += StickAxis(HosasBindings.Strafe);
            cmd.heave += StickAxis(HosasBindings.Heave);
            if (HosasBindings.Throttle == ThrottleMode.ForwardOnlyWithReverse)
            {
                // HOTAS throttle lever: bottom = stop, push for forward, same amount in reverse with the reverse button
                UpdateReverse();
                if (SliderAxis(HosasBindings.Surge, out float lever)) cmd.surge += HosasBindings.ForwardThrottle(lever, ReverseOn);
            }
            else cmd.surge += StickAxis(HosasBindings.Surge);
            // digital translation (HOTAS throttle hat · buttons): left/right · up/down
            cmd.sway += (Held(KeyBindings.StrafeRight) ? 1f : 0f) - (Held(KeyBindings.StrafeLeft) ? 1f : 0f);
            cmd.heave += (Held(KeyBindings.Up) ? 1f : 0f) - (Held(KeyBindings.Down) ? 1f : 0f);
            if (SliderAxis(HosasBindings.CruiseThrottle, out float thr))
            {
                cmd.throttleSliderRaw = thr;
                cmd.hasThrottleSlider = true;
            }
            if (SliderAxis(HosasBindings.SpeedLimit, out float sl))
            {
                cmd.speedLimitAxis = (sl + 1f) * 0.5f;   // default Invert (on) = pushing forward is faster
                cmd.hasSpeedLimitAxis = true;
            }

            // ── Buttons ──
            cmd.shoot |= Held(KeyBindings.Shoot);
            cmd.lockOn |= Held(KeyBindings.LockOn);
            cmd.boost |= Held(KeyBindings.Boost);
            cmd.gazeAim |= Held(KeyBindings.GazeAim);
            cmd.fireMissile |= Pressed(KeyBindings.FireMissile);
            cmd.aiPriority |= Pressed(KeyBindings.AiPriority);
            cmd.reload |= Pressed(KeyBindings.Reload);
            cmd.toggleDebug |= Pressed(KeyBindings.ToggleDebug);
            cmd.chaff |= Pressed(KeyBindings.Chaff);
            cmd.flare |= Pressed(KeyBindings.Flare);
            if (Pressed(KeyBindings.Weapon1)) cmd.weaponSelect = PilotWeapon.Gun;
            else if (Pressed(KeyBindings.Weapon2)) cmd.weaponSelect = PilotWeapon.Rifle;
            else if (Pressed(KeyBindings.Weapon3)) cmd.weaponSelect = PilotWeapon.Missile;
            else if (Pressed(KeyBindings.WeaponCannon)) cmd.weaponSelect = PilotWeapon.Cannon;
            if (Pressed(KeyBindings.WeaponNext)) cmd.weaponCycle += 1;
            if (Pressed(KeyBindings.SpeedUp)) cmd.speedLimitStep += 1;
            if (Pressed(KeyBindings.SpeedDown)) cmd.speedLimitStep -= 1;

            // ── FBW mode · assist layer ──
            if (Pressed(KeyBindings.FbwModeCruise)) cmd.fbwModeSelect = 1;
            else if (Pressed(KeyBindings.FbwModeNormal)) cmd.fbwModeSelect = 2;
            else if (Pressed(KeyBindings.FbwModeExtreme)) cmd.fbwModeSelect = 3;
            else if (Pressed(KeyBindings.FbwModeBarebone)) cmd.fbwModeSelect = 4;
            cmd.fbwModeCycle |= Pressed(KeyBindings.FbwModeCycle);
            if (Pressed(KeyBindings.FbwLayerUp)) cmd.fbwLayerStep += 1;
            if (Pressed(KeyBindings.FbwLayerDown)) cmd.fbwLayerStep -= 1;
        }

        /// <summary>All control names of connected joysticks — for checking the layout when a real stick arrives.</summary>
        public static string DescribeDevices()
        {
            var sb = new StringBuilder();
            if (Joystick.all.Count == 0) sb.AppendLine("(no joystick)");
            foreach (var j in Joystick.all)
            {
                sb.AppendLine($"{j.displayName}  id={j.deviceId}  layout={j.layout}  key={StableId(j)}");
                foreach (var c in j.allControls)
                    if (!c.synthetic) sb.AppendLine($"    {c.path}  ({c.layout})");
            }
            return sb.ToString();
        }

        /// <summary>Reads axes · buttons · hats from one joystick. Matches HID auto-layout names.</summary>
        public sealed class StickReader
        {
            public readonly Joystick Device;
            readonly AxisControl twist, slider;
            readonly ButtonControl[] buttons = new ButtonControl[17];  // 1-based
            readonly Vector2Control hat;
            bool sliderSigned;

            public StickReader(Joystick j)
            {
                Device = j;
                twist = j.twist ?? j.TryGetChildControl<AxisControl>("rz");
                slider = j.TryGetChildControl<AxisControl>("slider")
                         ?? j.TryGetChildControl<AxisControl>("throttle")
                         ?? j.TryGetChildControl<AxisControl>("z");
                buttons[1] = j.trigger ?? j.TryGetChildControl<ButtonControl>("trigger");
                for (int i = 2; i < buttons.Length; i++)
                    buttons[i] = j.TryGetChildControl<ButtonControl>("button" + i);
                hat = j.hatswitch ?? j.TryGetChildControl<Vector2Control>("hat");
            }

            // idle-value guard: 0 for each axis until it moves once (0.15) from its first read value
            readonly float[] init = { float.NaN, float.NaN, float.NaN, float.NaN };
            readonly bool[] moved = new bool[4];

            float Guard(int i, float v)
            {
                if (moved[i]) return v;
                if (float.IsNaN(init[i])) init[i] = v;
                else if (Mathf.Abs(v - init[i]) > 0.15f) moved[i] = true;
                return moved[i] ? v : 0f;
            }

            public float X => Guard(0, Device.stick != null ? Device.stick.x.ReadValue() : 0f);
            public float Y => Guard(1, Device.stick != null ? Device.stick.y.ReadValue() : 0f);
            public float Twist => Guard(2, twist != null ? twist.ReadValue() : 0f);
            public bool HasSlider => slider != null;
            /// <summary>Hat direction (-1..1, 0 if none) — for the cockpit virtual joystick display.</summary>
            public Vector2 Hat => hat != null ? hat.ReadValue() : Vector2.zero;
            /// <summary>Trigger press amount 0..1.</summary>
            public float TriggerValue => buttons[1] != null ? buttons[1].ReadValue() : 0f;

            /// <summary>Raw values for the debug display (before the idle-value guard).</summary>
            public string RawAxes()
            {
                float x = Device.stick != null ? Device.stick.x.ReadValue() : 0f, y = Device.stick != null ? Device.stick.y.ReadValue() : 0f;
                string tw = twist != null ? $"{twist.ReadValue():+0.00;-0.00}" : "none";
                string sl = slider != null ? $"{slider.ReadValue():0.00}" : "none";
                Vector2 h = hat != null ? hat.ReadValue() : Vector2.zero;
                return $"X {x:+0.00;-0.00}  Y {y:+0.00;-0.00}  twist {tw}  slider {sl}  hat {h.x:0},{h.y:0}";
            }

            /// <summary>Slider 0..1 (-1 if it hasn't moved yet). Detects and converts devices that report -1..1 automatically.</summary>
            public float Slider01
            {
                get
                {
                    if (slider == null) return 0f;
                    float raw = slider.ReadValue();
                    if (Guard(3, raw) == 0f && !moved[3]) return -1f;
                    float v = raw;
                    if (v < -0.01f) sliderSigned = true;
                    return sliderSigned ? (v + 1f) * 0.5f : Mathf.Clamp01(v);
                }
            }

            /// <summary>
            /// Slider -1..1 (no invert). false if it hasn't moved yet (idle-value guard).
            /// Devices reporting 0..1 are expanded to -1..1 (seen as a -1..1 device once any negative value arrives).
            /// </summary>
            public bool TryReadSliderSigned(out float v)
            {
                v = 0f;
                if (slider == null) return false;
                float raw = slider.ReadValue();
                if (Guard(3, raw) == 0f && !moved[3]) return false;
                if (raw < -0.01f) sliderSigned = true;
                v = sliderSigned ? Mathf.Clamp(raw, -1f, 1f) : Mathf.Clamp01(raw) * 2f - 1f;
                return true;
            }

            public bool Held(int n) => n < buttons.Length && buttons[n] != null && buttons[n].isPressed;
            public bool Pressed(int n) => n < buttons.Length && buttons[n] != null && buttons[n].wasPressedThisFrame;

            Vector2 prevHat;
            int hatFrame = -1;
            Vector2 hatNow;

            void SampleHat()
            {
                if (hatFrame == Time.frameCount) return;
                prevHat = hatNow;
                hatNow = Quantize(hat.ReadValue());
                hatFrame = Time.frameCount;
            }

            /// <summary>Whether the hat was newly pressed in direction dir this frame (4-way).</summary>
            public bool HatPressed(Vector2 dir)
            {
                if (hat == null) return false;
                SampleHat();
                return hatNow == dir && prevHat != dir;
            }

            /// <summary>The hat is held in direction dir.</summary>
            public bool HatHeld(Vector2 dir)
            {
                if (hat == null) return false;
                SampleHat();
                return hatNow == dir;
            }

            static Vector2 Quantize(Vector2 v)
            {
                if (v.sqrMagnitude < 0.25f) return Vector2.zero;
                return Mathf.Abs(v.x) > Mathf.Abs(v.y)
                    ? new Vector2(Mathf.Sign(v.x), 0f)
                    : new Vector2(0f, Mathf.Sign(v.y));
            }

            public string PressedButtons()
            {
                var sb = new StringBuilder();
                for (int i = 1; i < buttons.Length; i++)
                    if (Held(i)) sb.Append(i).Append(' ');
                return sb.Length > 0 ? sb.ToString() : "-";
            }
        }
    }

    /// <summary>PlayerPrefs can throw depending on the environment, so it's wrapped. Only for convenience settings like left/right assignment.</summary>
    static class PlayerPrefsSafe
    {
        public static string GetString(string key)
        {
            try { return PlayerPrefs.GetString(key, ""); } catch { return ""; }
        }

        public static void SetString(string key, string value)
        {
            try { PlayerPrefs.SetString(key, value); PlayerPrefs.Save(); } catch { /* a failed save doesn't affect behavior */ }
        }

        public static void Delete(string key)
        {
            try { PlayerPrefs.DeleteKey(key); } catch { }
        }
    }
}
