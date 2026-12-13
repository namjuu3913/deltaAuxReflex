using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.InputSystem;

namespace DeltaAux.Input
{
    /// <summary>
    /// Key bindings in one place — edit <b>keybindings.json</b> in the project folder (next to the executable in builds).
    /// On first run the file is created with the default bindings, so open it, change the lines you want and restart play.
    /// (Editor menu: DeltaAux → Input → Open Key Bindings / Reset Key Bindings)
    ///
    /// One line = one action, a list per device (several = any of them works, empty list = unused on that device):
    ///   keyboardMouse : "q" · "shift" · "space" · "f1" · "1" · "leftCtrl" (key name = Input System key name)
    ///                   "mouse:left" · "mouse:right" · "mouse:middle" · "mouse:forward" · "mouse:back"
    ///                   or an Input System path as-is ("&lt;Keyboard&gt;/numpad5", "&lt;Gamepad&gt;/buttonSouth" …)
    ///   hotas         : "R1"~"R16" right stick buttons, "L1"~"L16" left, "RHatUp/Down/Left/Right" · "LHatUp" … hats
    ///                   (T.16000M: 1 trigger · 2 beside the thumb · 3 head left · 4 head right · 5~16 base)
    ///   xr            : "RightTrigger" · "RightGrip" · "RightPrimary"(A) · "RightSecondary"(B) · "RightStickClick",
    ///                   "LeftTrigger" · "LeftGrip" · "LeftPrimary"(X) · "LeftSecondary"(Y) · "LeftStickClick" or a path
    /// Axes (stick · mouse look · wheel) stay as-is — the HOTAS axis layout is in the PilotInputSettings asset.
    /// Unknown action names · file errors log a console warning and only that line uses the default.
    /// </summary>
    public static class KeyBindings
    {
        public const string FileName = "keybindings.json";

        [Serializable]
        public sealed class Entry
        {
            public string action;
            public string description;
            public string[] keyboardMouse = new string[0];
            public string[] hotas = new string[0];
            public string[] xr = new string[0];
        }

        [Serializable]
        sealed class FileData
        {
            public string note;
            public Entry[] bindings;
        }

        // action names (constants used in code)
        public const string RollLeft = "RollLeft", RollRight = "RollRight", StrafeLeft = "StrafeLeft", StrafeRight = "StrafeRight",
            Down = "Down", Up = "Up", Backward = "Backward", Forward = "Forward",
            Boost = "Boost", Shoot = "Shoot", LockOn = "LockOn", GazeAim = "GazeAim", FireMissile = "FireMissile",
            AiPriority = "AiPriority", Reload = "Reload", ToggleDebug = "ToggleDebug",
            Weapon1 = "Weapon1", Weapon2 = "Weapon2", Weapon3 = "Weapon3", WeaponCannon = "WeaponCannon", WeaponNext = "WeaponNext",
            SpeedUp = "SpeedUp", SpeedDown = "SpeedDown", Chaff = "Chaff", Flare = "Flare",
            MockCalm = "MockCalm", MockFocus = "MockFocus", MockPanic = "MockPanic",
            ReleaseCursor = "ReleaseCursor", XrStickAlt = "XrStickAlt", MissileCursor = "MissileCursor",
            ThreatOverlay = "ThreatOverlay", SpawnEnemies = "SpawnEnemies", ToggleAi = "ToggleAi", Recenter = "Recenter",
            InputDebug = "InputDebug", HotasIdentify = "HotasIdentify", HotasDump = "HotasDump", SessionSummary = "SessionSummary",
            TestLaunchIr = "TestLaunchIr", TestLaunchArh = "TestLaunchArh", TestLaunchSam = "TestLaunchSam", TestClear = "TestClear",
            TerrainDebug = "TerrainDebug",
            FbwModeCycle = "FbwModeCycle", FbwModeCruise = "FbwModeCruise", FbwModeNormal = "FbwModeNormal",
            FbwModeExtreme = "FbwModeExtreme", FbwModeBarebone = "FbwModeBarebone", FbwLayerUp = "FbwLayerUp", FbwLayerDown = "FbwLayerDown",
            RebindMenu = "RebindMenu",
            RadialMenuToggle = "RadialMenuToggle", RadialHatUp = "RadialHatUp", RadialHatDown = "RadialHatDown",
            RadialHatLeft = "RadialHatLeft", RadialHatRight = "RadialHatRight",
            ReverseThrottle = "ReverseThrottle", VoicePtt = "VoicePtt";

        static Entry E(string action, string desc, string[] kb, string[] hotas = null, string[] xr = null) => new Entry
        {
            action = action, description = desc, keyboardMouse = kb ?? new string[0], hotas = hotas ?? new string[0], xr = xr ?? new string[0],
        };

        static string[] A(params string[] s) => s;

        /// <summary>Default bindings (same as the old hardcoded values + chaff/flares).</summary>
        public static Entry[] Defaults() => new[]
        {
            E(RollLeft, "Roll left", A("q")),
            E(RollRight, "Roll right", A("e")),
            E(StrafeLeft, "Strafe left", A("a")),
            E(StrafeRight, "Strafe right", A("d")),
            E(Down, "Move down", A("ctrl")),
            E(Up, "Move up", A("space")),
            E(Backward, "Move backward", A("s")),
            E(Forward, "Move forward", A("w")),
            E(Boost, "Boost (hold + direction)", A("shift"), A("L1"), A("LeftTrigger")),
            E(Shoot, "Fire (while lock button held) / energy sword", A("mouse:left"), A("R1"), A("RightTrigger")),
            E(LockOn, "Lock-on / fire mode (hold)", A("mouse:right"), A("R3"), A("RightGrip")),
            E(GazeAim, "Gaze aim (hold)", A("mouse:forward", "alt"), A("L2"), A("LeftStickClick")),
            E(FireMissile, "Launch missile", A("mouse:middle", "f"), A("R2"), A("RightPrimary")),
            E(AiPriority, "Request AI target priority", A("mouse:back", "t"), A("R4"), A("RightSecondary")),
            E(VoicePtt, "Voice command PTT (transmits while held)", A("v")),
            E(Reload, "Reload railgun", A("r"), A("L5"), A("LeftSecondary")),
            E(ToggleDebug, "Debug / tuning panel", A("backslash"), A("L4"), A("RightStickClick")),
            E(RadialMenuToggle, "Open/close FBW selector menu (flight mode · AI layer vertical list, single press)", A("tab"), A("L3")),
            E(RadialHatUp, "FBW menu up (keyboard fallback — joystick uses the left hat)", A("upArrow")),
            E(RadialHatDown, "FBW menu down", A("downArrow")),
            E(RadialHatLeft, "FBW menu back", A("leftArrow")),
            E(RadialHatRight, "FBW menu select", A("rightArrow")),
            E(Weapon1, "Weapon 1 Vulcan", A("1"), A("RHatUp")),
            E(Weapon2, "Weapon 2 Railgun", A("2"), A("RHatRight")),
            E(Weapon3, "Weapon 3 Missile", A("3"), A("RHatDown")),
            E(WeaponCannon, "Weapon 4 120 mm smoothbore cannon", A("4"), A("RHatLeft")),
            E(WeaponNext, "Next weapon", A(), A(), A("LeftPrimary")),
            E(SpeedUp, "Max speed +10 (mouse wheel also works)", A(), A("LHatUp")),
            E(SpeedDown, "Max speed -10", A(), A("LHatDown")),
            E(FbwModeCycle, "Cycle FBW mode (Cruise → Normal → Extreme → Barebone)", A("m")),
            E(FbwModeCruise, "FBW mode: Cruise", A()),
            E(FbwModeNormal, "FBW mode: Normal", A()),
            E(FbwModeExtreme, "FBW mode: Extreme", A()),
            E(FbwModeBarebone, "FBW mode: Barebone", A()),
            E(FbwLayerUp, "AI layer up (L1 NONE → L2 LLM → L3 LLM+NIL)", A("pageUp")),
            E(FbwLayerDown, "AI layer down (L3 → L2 → L1)", A("pageDown")),
            E(ReverseThrottle, "Throttle reverse (HOTAS: hold/toggle in forward-only throttle mode)", A()),
            E(Chaff, "Drop chaff", A("c"), A("LHatLeft")),
            E(Flare, "Drop flares", A("x"), A("LHatRight")),
            E(MockCalm, "Bio mock CALM", A("backquote")),
            E(MockFocus, "Bio mock FOCUS", A("f2")),
            E(MockPanic, "Bio mock PANIC", A("f3")),
            E(ReleaseCursor, "Release mouse cursor (click to capture again)", A("escape")),
            E(XrStickAlt, "VR: while held, left stick = roll · up/down", A(), A(), A("LeftGrip")),
            E(MissileCursor, "Missile cursor mode (while held, desktop)", A("alt")),
            E(ThreatOverlay, "Show threat list", A("f4")),
            E(SpawnEnemies, "Spawn enemies", A("f5")),
            E(ToggleAi, "Toggle AI intervention", A("f6")),
            E(Recenter, "Recenter VR seat · monitor", A("f7")),
            E(InputDebug, "Show input debug", A("f8")),
            E(RebindMenu, "Open/close HOSAS binding menu (assign hands · click to rebind)", A("f1")),
            E(HotasIdentify, "Assign HOTAS right-hand stick (then press any button)", A("f9")),
            E(HotasDump, "Print HOTAS control list to console", A("f10")),
            E(SessionSummary, "Print session summary", A("f11")),
            E(TestLaunchIr, "Test launch: IR short range", A("7")),
            E(TestLaunchArh, "Test launch: ARH medium range", A("8")),
            E(TestLaunchSam, "Test launch: large SAM", A("9")),
            E(TestClear, "Remove all test missiles", A("0")),
            E(TerrainDebug, "Terrain load diagnostics: toggle trees · grass · terrain in turn + show GPU time", A("f12")),
        };

        static Dictionary<string, Entry> table;
        static readonly Dictionary<string, InputAction> keyActions = new Dictionary<string, InputAction>();

        public static string FilePath => Path.GetFullPath(Path.Combine(Application.dataPath, "..", FileName));
        public static string LoadedFrom { get; private set; } = "";

        static Dictionary<string, Entry> Table
        {
            get
            {
                if (table == null) Load();
                return table;
            }
        }

        /// <summary>Reads the file (creates it with defaults if missing). Missing actions are filled with defaults.</summary>
        public static void Load()
        {
            table = new Dictionary<string, Entry>();
            foreach (var d in Defaults()) table[d.action] = d;
            string path = FilePath;
            try
            {
                if (!File.Exists(path))
                {
                    WriteDefaults();
                    return;
                }
                var data = JsonUtility.FromJson<FileData>(File.ReadAllText(path));
                bool missing = false;
                if (data?.bindings != null)
                {
                    var seen = new HashSet<string>();
                    Entry legacyMissile = null;   // file from before the laser was removed: Weapon3 = laser, Weapon4 = missile
                    foreach (var e in data.bindings)
                    {
                        if (e == null || string.IsNullOrEmpty(e.action)) continue;
                        if (e.action == LegacyWeapon4) { legacyMissile = e; continue; }
                        if (!table.ContainsKey(e.action))
                        {
                            Debug.LogWarning($"[KeyBindings] {FileName}: unknown action \"{e.action}\" — ignored");
                            continue;
                        }
                        e.keyboardMouse ??= new string[0];
                        e.hotas ??= new string[0];
                        e.xr ??= new string[0];
                        table[e.action] = e;
                        seen.Add(e.action);
                    }
                    foreach (var k in table.Keys) if (!seen.Contains(k)) missing = true;
                    if (legacyMissile != null)
                    {
                        // weapon 3 = missile: both the old weapon 3 (laser) keys + old weapon 4 (missile) keys select the missile (keys you used keep working)
                        var w3 = table[Weapon3];
                        w3.description = Get(Weapon3, Defaults()).description;
                        w3.keyboardMouse = Union(w3.keyboardMouse, legacyMissile.keyboardMouse);
                        w3.hotas = Union(w3.hotas, legacyMissile.hotas);
                        w3.xr = Union(w3.xr, legacyMissile.xr);
                        missing = true;   // rewrite to remove the Weapon4 line
                        Debug.Log($"[KeyBindings] Laser removed — weapon 3 = missile, old weapon 4 keys merged into weapon 3 ({FileName})");
                    }
                    // weapon 4 = 120 mm smoothbore cannon: move key 4 · right hat left (put into weapon 3 by the old missile merge) to the cannon (once)
                    if (!seen.Contains(WeaponCannon))
                    {
                        var w3 = table[Weapon3];
                        int kb = w3.keyboardMouse.Length, ho = w3.hotas.Length;
                        w3.keyboardMouse = Array.FindAll(w3.keyboardMouse, k => !string.Equals(k, "4", StringComparison.OrdinalIgnoreCase));
                        w3.hotas = Array.FindAll(w3.hotas, k => !string.Equals(k, "RHatLeft", StringComparison.OrdinalIgnoreCase));
                        if (w3.keyboardMouse.Length != kb || w3.hotas.Length != ho)
                            Debug.Log($"[KeyBindings] Weapon 4 = 120 mm smoothbore cannon — moved weapon 3's key 4 · RHatLeft to the cannon ({FileName})");
                    }
                    // since the radial menu uses left button 3 · Tab: reload L3 → L5, debug panel Tab → \ (moves old files once)
                    if (!seen.Contains(RadialMenuToggle))
                    {
                        if (Replace(table[Reload].hotas, "L3", "L5"))
                            Debug.Log($"[KeyBindings] Left button 3 = radial menu, reload moved to L5 ({FileName})");
                        if (Replace(table[ToggleDebug].keyboardMouse, "tab", "backslash"))
                            Debug.Log($"[KeyBindings] Tab = radial menu, debug panel moved to the \\ key ({FileName})");
                    }
                    // since F1 became the HOSAS menu, Bio CALM moved to ` (moved once if an old file still has F1 CALM)
                    if (!seen.Contains(RebindMenu) && seen.Contains(MockCalm)
                        && Array.Exists(table[MockCalm].keyboardMouse, k => string.Equals(k, "f1", StringComparison.OrdinalIgnoreCase)))
                    {
                        table[MockCalm].keyboardMouse = A("backquote");
                        Debug.Log($"[KeyBindings] F1 = HOSAS binding menu, Bio CALM moved to the ` key ({FileName})");
                    }
                }
                LoadedFrom = path;
                if (missing) Save();   // appends newly added actions (defaults) to the file — edited lines stay as-is
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[KeyBindings] Failed to read {path} — using default bindings: {ex.Message}");
            }
            ClearCache();
        }

        /// <summary>Missile select action name in files from before the laser was removed (moved to weapon 3 on read).</summary>
        const string LegacyWeapon4 = "Weapon4";

        static Entry Get(string action, Entry[] list) => Array.Find(list, e => e.action == action);

        static string[] Union(string[] a, string[] b)
        {
            var o = new List<string>(a ?? new string[0]);
            foreach (var k in b ?? new string[0])
                if (!o.Exists(x => string.Equals(x, k, StringComparison.OrdinalIgnoreCase))) o.Add(k);
            return o.ToArray();
        }

        static bool Replace(string[] list, string from, string to)
        {
            bool any = false;
            for (int i = 0; i < list.Length; i++)
                if (string.Equals(list[i], from, StringComparison.OrdinalIgnoreCase)) { list[i] = to; any = true; }
            return any;
        }

        /// <summary>Writes the file fresh with the default bindings (overwrites the existing file).</summary>
        public static void WriteDefaults()
        {
            table = new Dictionary<string, Entry>();
            foreach (var d in Defaults()) table[d.action] = d;
            Save();
        }

        static void Save()
        {
            var list = new List<Entry>();
            foreach (var d in Defaults()) list.Add(table[d.action]);
            var data = new FileData
            {
                note = "Key bindings — edit a line and restart play. keyboardMouse: \"q\" \"shift\" \"f1\" \"mouse:left\" or a \"<Keyboard>/...\" path / " +
                       "hotas: \"R1\"~\"R16\" \"L1\"~ \"RHatUp\" \"LHatLeft\" / xr: \"RightTrigger\" \"LeftGrip\" \"RightPrimary\"(A) ... empty list = unused",
                bindings = list.ToArray(),
            };
            try
            {
                File.WriteAllText(FilePath, JsonUtility.ToJson(data, true));
                LoadedFrom = FilePath;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[KeyBindings] Failed to write {FilePath}: {ex.Message}");
            }
            ClearCache();
        }

        static void ClearCache()
        {
            foreach (var a in keyActions.Values) a.Dispose();
            keyActions.Clear();
        }

        public static Entry Get(string action) => Table.TryGetValue(action, out var e) ? e : null;

        /// <summary>Keyboard · mouse binding to an Input System path.</summary>
        public static IEnumerable<string> KeyboardPaths(string action)
        {
            var e = Get(action);
            if (e == null) yield break;
            foreach (var k in e.keyboardMouse)
            {
                var p = KeyboardPath(k);
                if (p != null) yield return p;
            }
        }

        public static string KeyboardPath(string token)
        {
            if (string.IsNullOrWhiteSpace(token)) return null;
            string t = token.Trim();
            if (t.StartsWith("<")) return t;
            if (t.StartsWith("mouse:", StringComparison.OrdinalIgnoreCase))
            {
                switch (t.Substring(6).ToLowerInvariant())
                {
                    case "left": return "<Mouse>/leftButton";
                    case "right": return "<Mouse>/rightButton";
                    case "middle": return "<Mouse>/middleButton";
                    case "forward": return "<Mouse>/forwardButton";
                    case "back": return "<Mouse>/backButton";
                    default: Debug.LogWarning($"[KeyBindings] Unknown mouse button \"{t}\" (left/right/middle/forward/back)"); return null;
                }
            }
            return "<Keyboard>/" + t;
        }

        /// <summary>VR binding to an Input System path.</summary>
        public static IEnumerable<string> XrPaths(string action)
        {
            var e = Get(action);
            if (e == null) yield break;
            foreach (var k in e.xr)
            {
                if (string.IsNullOrWhiteSpace(k)) continue;
                string t = k.Trim();
                if (t.StartsWith("<")) { yield return t; continue; }
                string hand = t.StartsWith("Left") ? "LeftHand" : t.StartsWith("Right") ? "RightHand" : null;
                string usage = t.Replace("Left", "").Replace("Right", "") switch
                {
                    "Trigger" => "TriggerButton",
                    "Grip" => "GripButton",
                    "Primary" => "PrimaryButton",
                    "Secondary" => "SecondaryButton",
                    "StickClick" => "Primary2DAxisClick",
                    "Menu" => "MenuButton",
                    _ => null,
                };
                if (hand == null || usage == null) { Debug.LogWarning($"[KeyBindings] Unknown VR button \"{t}\""); continue; }
                yield return $"<XRController>{{{hand}}}/{{{usage}}}";
            }
        }

        /// <summary>HOTAS token list ("R1", "LHatUp" …).</summary>
        public static string[] Hotas(string action) => Get(action)?.hotas ?? new string[0];

        /// <summary>Current binding as a human-readable string (HUD · help).</summary>
        public static string Describe(string action)
        {
            var e = Get(action);
            if (e == null) return "-";
            var parts = new List<string>();
            parts.AddRange(e.keyboardMouse);
            parts.AddRange(e.hotas);
            parts.AddRange(e.xr);
            return parts.Count > 0 ? string.Join(" / ", parts) : "-";
        }

        // ─────────────────────────────────────────────
        //  Keyboard-only system keys (debug · testing — not flight commands)
        // ─────────────────────────────────────────────

        static InputAction KeyAction(string action)
        {
            if (keyActions.TryGetValue(action, out var a)) return a;
            a = new InputAction(action, InputActionType.Button);
            foreach (var p in KeyboardPaths(action)) a.AddBinding(p);
            a.Enable();
            keyActions[action] = a;
            return a;
        }

        /// <summary>Pressed this frame (in Update).</summary>
        public static bool Pressed(string action) => KeyAction(action).WasPressedThisFrame();

        /// <summary>Held.</summary>
        public static bool Held(string action) => KeyAction(action).IsPressed();
    }
}
