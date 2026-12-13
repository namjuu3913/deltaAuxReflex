using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.InputSystem;

namespace DeltaAux.Input
{
    public enum HosasHand { Left, Right }

    /// <summary>Surge axis interpretation: centered 0 (HOSAS stick) / 0 at the bottom, push for forward + reverse button (HOTAS throttle lever).</summary>
    public enum ThrottleMode { CenterZero, ForwardOnlyWithReverse }

    /// <summary>Reverse button: while held / press once to switch on and off.</summary>
    public enum ReverseMode { Hold, Toggle }

    /// <summary>
    /// Dual joystick (HOSAS) bindings — InputActionMap "HOSAS" built in code + local JSON (persistentDataPath/hosas_bindings.json).
    ///
    /// Left/right hand: two identical models can't be told apart by path, so HotasDuoSource puts a usage tag
    /// (LeftHand / RightHand) on the assigned devices and every binding includes the hand, like "&lt;Joystick&gt;{RightHand}/button3".
    /// → right-hand bindings never receive left-stick input (per device instance).
    ///
    /// Default bindings = from existing settings: axes from PilotInputSettings (rightX → Roll …), buttons from the "hotas" column of keybindings.json ("R1", "LHatUp").
    /// On top of that, click-rebinding results (SaveBindingOverridesAsJson) · Invert · left/right device assignment are saved to JSON.
    /// Auto-saved on every change, auto-loaded on first use (HotasDuoSource.Enable).
    /// </summary>
    public static class HosasBindings
    {
        public const string FileName = "hosas_bindings.json";
        public const string LeftUsage = "LeftHand", RightUsage = "RightHand";

        // ── Axis actions ──
        public const string Pitch = "Pitch", Roll = "Roll", Yaw = "Yaw", Strafe = "Strafe", Heave = "Heave", Surge = "Surge",
            CruiseThrottle = "CruiseThrottle", SpeedLimit = "SpeedLimit";
        /// <summary>FBW selector menu hat (Vector2 / Dpad) — default is the left-hand top hat. (Action name kept for saved binding compatibility)</summary>
        public const string RadialMenuHat = "RadialMenuHat";

        /// <summary>
        /// The FBW selector menu is open (set by CockpitFbwSelector). While open, other button actions using the hat (speed ± · chaff · flares etc.)
        /// do not fire. Other actions sharing the menu toggle button's control are always blocked. Flight axes are unaffected.
        /// </summary>
        public static bool RadialMenuOpen;

        public sealed class Item
        {
            public string action, label, group;
            public bool isAxis;
            public bool isHat;
        }

        /// <summary>Button actions read by HOTAS (same names as KeyBindings — same actions as keyboard · VR).</summary>
        public static readonly string[] ButtonActions =
        {
            KeyBindings.RadialMenuToggle,
            KeyBindings.ReverseThrottle, KeyBindings.StrafeLeft, KeyBindings.StrafeRight, KeyBindings.Up, KeyBindings.Down,
            KeyBindings.FbwModeCycle, KeyBindings.FbwModeCruise, KeyBindings.FbwModeNormal, KeyBindings.FbwModeExtreme,
            KeyBindings.FbwModeBarebone, KeyBindings.FbwLayerUp, KeyBindings.FbwLayerDown,
            KeyBindings.Shoot, KeyBindings.LockOn, KeyBindings.FireMissile, KeyBindings.AiPriority, KeyBindings.Boost,
            KeyBindings.GazeAim, KeyBindings.Reload, KeyBindings.ToggleDebug,
            KeyBindings.Weapon1, KeyBindings.Weapon2, KeyBindings.Weapon3, KeyBindings.WeaponCannon, KeyBindings.WeaponNext,
            KeyBindings.SpeedUp, KeyBindings.SpeedDown, KeyBindings.Chaff, KeyBindings.Flare,
            KeyBindings.VoicePtt,
        };

        static readonly (string action, string label)[] AxisList =
        {
            (Pitch, "Pitch — nose up/down"), (Roll, "Roll — roll left/right"), (Yaw, "Yaw — turn left/right"),
            (Strafe, "Strafe (X) — move left/right"), (Heave, "Heave (Y) — move up/down"), (Surge, "Surge (Z) — move fore/aft"),
            (CruiseThrottle, "Cruise Throttle Slider — cruise throttle"), (SpeedLimit, "Speed Limit Slider — top speed setting"),
        };

        static readonly HashSet<string> SliderAxes = new HashSet<string> { CruiseThrottle, SpeedLimit };

        /// <summary>For tests: changes the save path (null = persistentDataPath).</summary>
        public static string FilePathOverride;
        public static string FilePath => FilePathOverride ?? Path.Combine(Application.persistentDataPath, FileName);

        /// <summary>Bindings · Invert · left/right assignment changed (UI refresh · idle-value guard reset).</summary>
        public static event Action Changed;

        static InputActionAsset asset;
        static InputActionMap map;
        static List<Item> items;
        static readonly Dictionary<string, bool> invert = new Dictionary<string, bool>();
        static readonly Dictionary<string, bool> defaultInvert = new Dictionary<string, bool>();
        static PilotInputSettings source;
        static InputActionRebindingExtensions.RebindingOperation rebind;

        // left/right device assignment (HotasDuoSource.StableId + connection order among the same ID)
        public static string RightId { get; private set; } = "";
        public static int RightRank { get; private set; } = -1;
        public static string LeftId { get; private set; } = "";
        public static int LeftRank { get; private set; } = -1;

        public static InputActionMap Map { get { Ensure(); return map; } }

        /// <summary>
        /// HotasDuoSource has built and enabled the map. External code (voice PTT etc.) checks this first — touching Map first
        /// would build the map with the default axis layout, without PilotInputSettings.
        /// </summary>
        public static bool IsActive => map != null && map.enabled;
        public static IReadOnlyList<Item> Items { get { Ensure(); return items; } }
        public static bool IsRebinding => rebind != null;
        public static string LoadedFrom { get; private set; } = "";

        /// <summary>Basis for the default bindings (axis layout). If called before first use, the map is built with these settings.</summary>
        public static void Initialize(PilotInputSettings settings)
        {
            if (map != null) return;
            source = settings;
            Ensure();
        }

        static void Ensure()
        {
            if (map != null) return;
            Build();
            Load();
        }

        // ─────────────────────────────────────────────
        //  Actions · default bindings
        // ─────────────────────────────────────────────
        static void Build()
        {
            var s = source != null ? source : ScriptableObject.CreateInstance<PilotInputSettings>();
            asset = ScriptableObject.CreateInstance<InputActionAsset>();
            asset.name = "HOSAS";
            map = asset.AddActionMap("HOSAS");
            items = new List<Item>();
            invert.Clear();
            defaultInvert.Clear();

            foreach (var (action, label) in AxisList)
            {
                map.AddAction(action, InputActionType.Value).expectedControlType = "Axis";
                items.Add(new Item { action = action, label = label, group = "Flight axes", isAxis = true });
                defaultInvert[action] = false;
            }
            // axis defaults: PilotInputSettings physical axis → target
            AddAxisDefault(s.rightX, RightUsage, "stick/x");
            AddAxisDefault(s.rightY, RightUsage, "stick/y");
            AddAxisDefault(s.rightTwist, RightUsage, "{Twist}");
            AddAxisDefault(s.rightSlider, RightUsage, "slider", "throttle");
            AddAxisDefault(s.leftX, LeftUsage, "stick/x");
            AddAxisDefault(s.leftY, LeftUsage, "stick/y");
            AddAxisDefault(s.leftTwist, LeftUsage, "{Twist}");
            AddAxisDefault(s.leftSlider, LeftUsage, "slider", "throttle");
            // cruise throttle: left-hand base slider (same physical axis as the top speed slider — used as the throttle in Cruise)
            AddPaths(map.FindAction(CruiseThrottle), LeftUsage, "slider", "throttle");

            foreach (var action in ButtonActions)
            {
                var a = map.AddAction(action, InputActionType.Button);
                var e = KeyBindings.Get(action);
                items.Add(new Item
                {
                    action = action, label = e?.description ?? action, isAxis = false,
                    group = action.StartsWith("Fbw") ? "FBW mode · assist layer" : action.StartsWith("Radial") ? "FBW selector menu (left hand)"
                        : IsDigitalMove(action) ? "Translation — HOTAS (hat · button digital translation, reverse)" : "Weapons · misc",
                });
                foreach (var tok in KeyBindings.Hotas(action))
                {
                    var p = TokenToPath(tok);
                    if (p != null) a.AddBinding(p);
                }
                if (a.bindings.Count == 0) a.AddBinding("");   // empty slot (rebinding target)
            }
            // FBW selector menu hat: the whole left-hand top hat (Vector2)
            var hatAction = map.AddAction(RadialMenuHat, InputActionType.Value);
            hatAction.expectedControlType = "Dpad";
            hatAction.AddBinding($"<Joystick>{{{LeftUsage}}}/hat");
            items.Insert(items.FindIndex(i => i.action == KeyBindings.RadialMenuToggle) + 1,
                new Item { action = RadialMenuHat, label = "FBW selector menu hat (▲▼ move · ▶ select · ◀ back)", group = "FBW selector menu (left hand)", isHat = true });

            foreach (var kv in defaultInvert) invert[kv.Key] = kv.Value;
            foreach (var a in map.actions) FixBindingIds(a);
        }

        /// <summary>
        /// Binding IDs are fixed as "action name + index" — bindings created in code get a new GUID every run,
        /// so LoadBindingOverridesFromJson, which matches by ID only, would not find the previous save.
        /// </summary>
        static void FixBindingIds(InputAction a)
        {
            using var md5 = System.Security.Cryptography.MD5.Create();
            for (int i = 0; i < a.bindings.Count; i++)
            {
                var b = a.bindings[i];
                b.id = new Guid(md5.ComputeHash(System.Text.Encoding.UTF8.GetBytes($"DeltaAux.HOSAS/{a.name}/{i}")));
                a.ChangeBinding(i).To(b);
            }
        }

        static void AddAxisDefault(HotasAxisBinding b, string hand, params string[] controls)
        {
            string action = b.target switch
            {
                HotasAxisTarget.Pitch => Pitch,
                HotasAxisTarget.Yaw => Yaw,
                HotasAxisTarget.Roll => Roll,
                HotasAxisTarget.Sway => Strafe,
                HotasAxisTarget.Heave => Heave,
                HotasAxisTarget.Surge => Surge,
                HotasAxisTarget.SpeedLimit => SpeedLimit,
                _ => null,
            };
            if (action == null) return;
            var a = map.FindAction(action);
            if (a.bindings.Count == 0) defaultInvert[action] = b.invert;   // the first physical axis's invert is the default
            AddPaths(a, hand, controls);
        }

        static void AddPaths(InputAction a, string hand, params string[] controls)
        {
            foreach (var c in controls) a.AddBinding($"<Joystick>{{{hand}}}/{c}");
        }

        /// <summary>keybindings.json token → path. "R1" = right-hand trigger, "L5" = left-hand button5, "RHatUp" = right-hand hat up.</summary>
        public static string TokenToPath(string tok)
        {
            if (string.IsNullOrWhiteSpace(tok) || tok.Length < 2) return null;
            string t = tok.Trim();
            string hand = t[0] == 'R' || t[0] == 'r' ? RightUsage : t[0] == 'L' || t[0] == 'l' ? LeftUsage : null;
            if (hand == null) return null;
            string rest = t.Substring(1);
            if (rest.StartsWith("Hat", StringComparison.OrdinalIgnoreCase))
            {
                string dir = rest.Substring(3).ToLowerInvariant();
                if (dir != "up" && dir != "down" && dir != "left" && dir != "right") return null;
                return $"<Joystick>{{{hand}}}/hat/{dir}";
            }
            if (!int.TryParse(rest, out int n) || n < 1) return null;
            return $"<Joystick>{{{hand}}}/" + (n == 1 ? "trigger" : "button" + n);
        }

        // ─────────────────────────────────────────────
        //  Reading (HotasDuoSource)
        // ─────────────────────────────────────────────
        public static bool IsSlider(string action) => SliderAxes.Contains(action);

        static bool IsDigitalMove(string action) =>
            action == KeyBindings.ReverseThrottle || action == KeyBindings.StrafeLeft || action == KeyBindings.StrafeRight
            || action == KeyBindings.Up || action == KeyBindings.Down;

        // ── HOTAS options (saved to JSON) ──
        public static ThrottleMode Throttle { get; private set; } = ThrottleMode.CenterZero;
        public static ReverseMode Reverse { get; private set; } = ReverseMode.Hold;

        public static void SetThrottleMode(ThrottleMode m)
        {
            Ensure();
            Throttle = m;
            Save();
        }

        public static void SetReverseMode(ReverseMode m)
        {
            Ensure();
            Reverse = m;
            Save();
        }

        /// <summary>
        /// Forward-only throttle: lever value (-1 bottom … +1 top, after Invert) → forward 0..1, negative when reversing.
        /// Within the bottom deadzone it is 0 (stop).
        /// </summary>
        public static float ForwardThrottle(float lever, bool reverse, float deadzone = 0.04f)
        {
            float v = Mathf.Clamp01((lever + 1f) * 0.5f);
            v = v <= deadzone ? 0f : (v - deadzone) / Mathf.Max(1f - deadzone, 1e-3f);
            return reverse ? -v : v;
        }
        public static bool GetInvert(string action) => invert.TryGetValue(action, out bool v) && v;

        public static float ReadAxis(string action)
        {
            var a = Map.FindAction(action);
            return a != null ? a.ReadValue<float>() : 0f;
        }

        public static bool Held(string action)
        {
            var a = Map.FindAction(action);
            return a != null && a.IsPressed();
        }

        public static bool Pressed(string action)
        {
            var a = Map.FindAction(action);
            return a != null && a.WasPressedThisFrame();
        }

        public static Vector2 ReadHat(string action = RadialMenuHat)
        {
            var a = Map.FindAction(action);
            return a != null ? a.ReadValue<Vector2>() : Vector2.zero;
        }

        /// <summary>
        /// The FBW selector menu captures this action's control: the same control as the toggle button (always), the same hat as the menu hat while the menu is open.
        /// </summary>
        public static bool CapturedByRadial(string action)
        {
            if (action == KeyBindings.RadialMenuToggle || action == RadialMenuHat) return false;
            var a = Map.FindAction(action);
            if (a == null) return false;
            if (Shares(a, map.FindAction(KeyBindings.RadialMenuToggle))) return true;
            return RadialMenuOpen && Shares(a, map.FindAction(RadialMenuHat));
        }

        static bool Shares(InputAction a, InputAction owner)
        {
            if (owner == null) return false;
            foreach (var c in a.controls)
                foreach (var o in owner.controls)
                    for (var p = c; p != null; p = p.parent)
                        if (p == o) return true;   // same control or a child of it (hat/up ⊂ hat)
            return false;
        }

        // ─────────────────────────────────────────────
        //  Settings changes (UI) — all auto-saved
        // ─────────────────────────────────────────────
        public static void SetInvert(string action, bool value)
        {
            Ensure();
            invert[action] = value;
            Save();
        }

        /// <summary>Saves the left/right device assignment (called by HotasDuoSource.AssignHand).</summary>
        public static void SetHand(HosasHand hand, string stableId, int rank)
        {
            Ensure();
            if (hand == HosasHand.Right) { RightId = stableId ?? ""; RightRank = rank; }
            else { LeftId = stableId ?? ""; LeftRank = rank; }
            // if the same device was also assigned to the other hand, clear the other hand (the remaining stick becomes the other hand)
            if (hand == HosasHand.Right && LeftId == RightId && LeftRank == RightRank) { LeftId = ""; LeftRank = -1; }
            if (hand == HosasHand.Left && LeftId == RightId && LeftRank == RightRank) { RightId = ""; RightRank = -1; }
            Save();
        }

        public static void ClearHands()
        {
            Ensure();
            RightId = LeftId = "";
            RightRank = LeftRank = -1;
            Save();
        }

        public static void ResetAction(string action)
        {
            CancelRebind();
            var a = Map.FindAction(action);
            if (a == null) return;
            a.RemoveAllBindingOverrides();
            if (defaultInvert.TryGetValue(action, out bool d)) invert[action] = d;
            Save();
        }

        public static void ResetAll()
        {
            CancelRebind();
            Map.RemoveAllBindingOverrides();
            invert.Clear();
            foreach (var kv in defaultInvert) invert[kv.Key] = kv.Value;
            Throttle = ThrottleMode.CenterZero;
            Reverse = ReverseMode.Hold;
            Save();
        }

        /// <summary>
        /// Click rebinding: replaces binding 0 with the next joystick control that moves and disables the other default bindings.
        ///   · only left/right-assigned joysticks are candidates (generated path has {LeftHand}/{RightHand} — keeps the hand distinction)
        ///   · jitter guard: must move more than 0.5 (axes already deflected at the start must move further)
        ///   · button actions: exclude stick axes · twist · base throttle slider / axis actions: exclude buttons · hats
        ///   · Esc = cancel
        /// done(true = changed).
        /// </summary>
        public static bool StartRebind(string action, Action<bool> done)
        {
            CancelRebind();
            var a = Map.FindAction(action);
            if (a == null) { done?.Invoke(false); return false; }
            bool hat = a.expectedControlType == "Dpad";
            bool axis = !hat && a.type == InputActionType.Value;
            bool wasEnabled = map.enabled;
            map.Disable();   // actions must be disabled during rebinding

            var op = a.PerformInteractiveRebinding(0)
                .WithControlsHavingToMatchPath($"<Joystick>{{{LeftUsage}}}")
                .WithControlsHavingToMatchPath($"<Joystick>{{{RightUsage}}}")
                .WithExpectedControlType(hat ? "Dpad" : axis ? "Axis" : "Button")
                .WithMagnitudeHavingToBeGreaterThan(0.5f)
                .WithCancelingThrough("<Keyboard>/escape")
                .OnMatchWaitForAnother(0.1f)
                .OnGeneratePath(GeneratePath);
            if (axis)
            {
                foreach (var p in new[] { "<Joystick>/trigger", "<Joystick>/button*", "<Joystick>/hat", "<Joystick>/hat/*",
                                          "<Joystick>/stick/up", "<Joystick>/stick/down", "<Joystick>/stick/left", "<Joystick>/stick/right" })
                    op.WithControlsExcluding(p);
            }
            else if (hat)
            {
                foreach (var p in new[] { "<Joystick>/stick", "<Joystick>/stick/*" })
                    op.WithControlsExcluding(p);
            }
            else
            {
                foreach (var p in new[] { "<Joystick>/stick", "<Joystick>/stick/*", "<Joystick>/{Twist}", "<Joystick>/twist",
                                          "<Joystick>/rz", "<Joystick>/z", "<Joystick>/slider", "<Joystick>/throttle",
                                          "<HID>/slider", "<HID>/throttle", "<HID>/rz", "<HID>/z" })
                    op.WithControlsExcluding(p);
            }
            op.OnComplete(o =>
                {
                    for (int i = 1; i < a.bindings.Count; i++) a.ApplyBindingOverride(i, "");   // disable the other default bindings
                    Finish(o, wasEnabled);
                    Save();
                    done?.Invoke(true);
                })
              .OnCancel(o =>
                {
                    Finish(o, wasEnabled);
                    done?.Invoke(false);
                });
            rebind = op;
            op.Start();
            return true;
        }

        public static void CancelRebind()
        {
            if (rebind != null) rebind.Cancel();
        }

        static void Finish(InputActionRebindingExtensions.RebindingOperation o, bool enable)
        {
            if (rebind == o) rebind = null;
            o.Dispose();
            if (enable) map.Enable();
        }

        /// <summary>Captured control → "&lt;Joystick&gt;{RightHand}/button3" (including that device's hand tag).</summary>
        static string GeneratePath(InputControl c)
        {
            string hand = HandOf(c.device);
            if (hand == null) return null;   // (doesn't happen because of the candidate restriction)
            return $"<Joystick>{{{hand}}}" + c.path.Substring(c.device.path.Length);
        }

        public static string HandOf(InputDevice d)
        {
            if (d == null) return null;
            foreach (var u in d.usages)
            {
                if (u == RightUsage) return RightUsage;
                if (u == LeftUsage) return LeftUsage;
            }
            return null;
        }

        /// <summary>UI display: "Right Button 3 / Right Hat Up" (disabled bindings · empty slots omitted).</summary>
        public static string Describe(string action)
        {
            var a = Map.FindAction(action);
            if (a == null) return "-";
            var parts = new List<string>();
            for (int i = 0; i < a.bindings.Count; i++)
            {
                string p = a.bindings[i].effectivePath;
                if (string.IsNullOrEmpty(p)) continue;
                string hand = p.Contains("{" + RightUsage + "}") ? "Right " : p.Contains("{" + LeftUsage + "}") ? "Left " : "";
                string ctl = InputControlPath.ToHumanReadableString(p, InputControlPath.HumanReadableStringOptions.OmitDevice);
                string s = hand + ctl;
                if (!parts.Contains(s)) parts.Add(s);
            }
            return parts.Count > 0 ? string.Join(" / ", parts) : "(none)";
        }

        public static bool IsOverridden(string action)
        {
            var a = Map.FindAction(action);
            if (a == null) return false;
            foreach (var b in a.bindings) if (b.overridePath != null) return true;
            return defaultInvert.TryGetValue(action, out bool d) && GetInvert(action) != d;
        }

        // ─────────────────────────────────────────────
        //  JSON
        // ─────────────────────────────────────────────
        [Serializable]
        sealed class InvertEntry
        {
            public string action;
            public bool invert;
        }

        [Serializable]
        sealed class FileData
        {
            public string note;
            public string rightStick;
            public int rightRank = -1;
            public string leftStick;
            public int leftRank = -1;
            public List<InvertEntry> invert = new List<InvertEntry>();
            public string throttleMode = nameof(ThrottleMode.CenterZero);
            public string reverseMode = nameof(ReverseMode.Hold);
            public string bindingOverrides;
        }

        public static void Save()
        {
            if (map == null) return;
            var d = new FileData
            {
                note = "HOSAS bindings (changed in the in-game F1 menu). rightStick/leftStick = device ID, rank = connection order among the same ID. " +
                       "bindingOverrides = Input System SaveBindingOverridesAsJson",
                rightStick = RightId, rightRank = RightRank, leftStick = LeftId, leftRank = LeftRank,
                throttleMode = Throttle.ToString(), reverseMode = Reverse.ToString(),
                bindingOverrides = map.SaveBindingOverridesAsJson(),
            };
            foreach (var it in items)
                if (it.isAxis) d.invert.Add(new InvertEntry { action = it.action, invert = GetInvert(it.action) });
            try
            {
                string dir = Path.GetDirectoryName(FilePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(FilePath, JsonUtility.ToJson(d, true));
                LoadedFrom = FilePath;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[HOSAS] Failed to save {FilePath}: {ex.Message}");
            }
            Changed?.Invoke();
        }

        /// <summary>Reads the file if it exists (otherwise defaults — left/right assignment carries over the legacy F9 saved value).</summary>
        public static void Load()
        {
            if (map == null) { Ensure(); return; }
            map.RemoveAllBindingOverrides();
            invert.Clear();
            foreach (var kv in defaultInvert) invert[kv.Key] = kv.Value;
            RightId = LeftId = "";
            RightRank = LeftRank = -1;
            Throttle = ThrottleMode.CenterZero;
            Reverse = ReverseMode.Hold;
            LoadedFrom = "";
            try
            {
                if (File.Exists(FilePath))
                {
                    var d = JsonUtility.FromJson<FileData>(File.ReadAllText(FilePath));
                    if (d != null)
                    {
                        RightId = d.rightStick ?? "";
                        RightRank = d.rightRank;
                        LeftId = d.leftStick ?? "";
                        LeftRank = d.leftRank;
                        if (Enum.TryParse(d.throttleMode, out ThrottleMode tm)) Throttle = tm;
                        if (Enum.TryParse(d.reverseMode, out ReverseMode rm)) Reverse = rm;
                        if (d.invert != null)
                            foreach (var e in d.invert)
                                if (e != null && invert.ContainsKey(e.action)) invert[e.action] = e.invert;
                        if (!string.IsNullOrEmpty(d.bindingOverrides)) map.LoadBindingOverridesFromJson(d.bindingOverrides);
                        LoadedFrom = FilePath;
                    }
                }
                else
                {
                    RightId = PlayerPrefsSafe.GetString(HotasDuoSource.RightIdPref);   // legacy F9 assignment
                    if (int.TryParse(PlayerPrefsSafe.GetString(HotasDuoSource.RightRankPref), out int r)) RightRank = r;
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[HOSAS] Failed to read {FilePath} — using default bindings: {ex.Message}");
            }
            Changed?.Invoke();
        }

        /// <summary>For tests: discards everything and rebuilds on next use.</summary>
        public static void ResetForTests(PilotInputSettings settings = null)
        {
            CancelRebind();
            map?.Disable();
            if (asset != null) UnityEngine.Object.Destroy(asset);
            asset = null;
            map = null;
            source = settings;
        }
    }
}
