using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.InputSystem;

namespace DeltaAux.Input
{
    public enum HosasHand { Left, Right }

    /// <summary>전후(Surge) 축 해석: 중앙 0 (HOSAS 스틱) / 맨 아래 0에서 밀면 전진 + 후진 버튼 (HOTAS 쓰로틀 레버).</summary>
    public enum ThrottleMode { CenterZero, ForwardOnlyWithReverse }

    /// <summary>후진 버튼: 누르는 동안 / 한 번 눌러 켜고 끔.</summary>
    public enum ReverseMode { Hold, Toggle }

    /// <summary>
    /// 듀얼 조이스틱(HOSAS) 바인딩 — 코드로 만든 InputActionMap "HOSAS" + 로컬 JSON (persistentDataPath/hosas_bindings.json).
    ///
    /// 왼손/오른손 구분: 같은 모델 2대는 경로로 구분이 안 되므로, HotasDuoSource가 지정된 장치에 usage 태그
    /// (LeftHand / RightHand)를 붙이고 모든 바인딩은 "&lt;Joystick&gt;{RightHand}/button3"처럼 손을 포함한다.
    /// → 오른손 바인딩은 왼손 스틱 입력을 절대 받지 않음 (장치 인스턴스 기준).
    ///
    /// 기본 바인딩 = 기존 설정에서: 축은 PilotInputSettings(rightX → Roll …), 버튼은 keybindings.json의 "hotas" 열("R1", "LHatUp").
    /// 그 위에 클릭 리바인딩 결과(SaveBindingOverridesAsJson) · Invert · 좌우 장치 지정을 JSON에 저장.
    /// 바뀔 때마다 자동 저장, 처음 쓰일 때(HotasDuoSource.Enable) 자동 로드.
    /// </summary>
    public static class HosasBindings
    {
        public const string FileName = "hosas_bindings.json";
        public const string LeftUsage = "LeftHand", RightUsage = "RightHand";

        // ── 축 액션 ──
        public const string Pitch = "Pitch", Roll = "Roll", Yaw = "Yaw", Strafe = "Strafe", Heave = "Heave", Surge = "Surge",
            CruiseThrottle = "CruiseThrottle", SpeedLimit = "SpeedLimit";
        /// <summary>FBW 선택 메뉴 햇 (Vector2 / Dpad) — 기본 왼손 상단 햇. (액션 이름은 저장된 바인딩 호환으로 그대로)</summary>
        public const string RadialMenuHat = "RadialMenuHat";

        /// <summary>
        /// FBW 선택 메뉴가 열려 있음 (CockpitFbwSelector가 설정). 열려 있는 동안 햇을 쓰는 다른 버튼 동작(속도 ± · 채프 · 플레어 등)은
        /// 발동하지 않음. 메뉴 토글 버튼과 같은 컨트롤을 쓰는 다른 동작은 늘 막힘. 비행 축은 영향 없음.
        /// </summary>
        public static bool RadialMenuOpen;

        public sealed class Item
        {
            public string action, label, group;
            public bool isAxis;
            public bool isHat;
        }

        /// <summary>HOTAS가 읽는 버튼 동작 (KeyBindings 이름 그대로 — 키보드 · VR과 같은 동작).</summary>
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
            (Pitch, "Pitch — 기수 올림/내림"), (Roll, "Roll — 좌우 롤"), (Yaw, "Yaw — 좌우 선회"),
            (Strafe, "Strafe (X) — 좌우 이동"), (Heave, "Heave (Y) — 상하 이동"), (Surge, "Surge (Z) — 전후 이동"),
            (CruiseThrottle, "Cruise Throttle Slider — 순항 쓰로틀"), (SpeedLimit, "Speed Limit Slider — 최고속 설정"),
        };

        static readonly HashSet<string> SliderAxes = new HashSet<string> { CruiseThrottle, SpeedLimit };

        /// <summary>테스트용: 저장 경로를 바꿈 (null = persistentDataPath).</summary>
        public static string FilePathOverride;
        public static string FilePath => FilePathOverride ?? Path.Combine(Application.persistentDataPath, FileName);

        /// <summary>바인딩 · Invert · 좌우 지정이 바뀜 (UI 갱신 · 정지값 보호 초기화).</summary>
        public static event Action Changed;

        static InputActionAsset asset;
        static InputActionMap map;
        static List<Item> items;
        static readonly Dictionary<string, bool> invert = new Dictionary<string, bool>();
        static readonly Dictionary<string, bool> defaultInvert = new Dictionary<string, bool>();
        static PilotInputSettings source;
        static InputActionRebindingExtensions.RebindingOperation rebind;

        // 좌우 장치 지정 (HotasDuoSource.StableId + 같은 ID 중 연결 순서)
        public static string RightId { get; private set; } = "";
        public static int RightRank { get; private set; } = -1;
        public static string LeftId { get; private set; } = "";
        public static int LeftRank { get; private set; } = -1;

        public static InputActionMap Map { get { Ensure(); return map; } }

        /// <summary>
        /// HotasDuoSource가 맵을 만들고 켰음. 외부(음성 PTT 등)는 이걸 먼저 확인 — Map에 먼저 손대면
        /// PilotInputSettings 없이 기본 축 배치로 맵이 만들어져 버림.
        /// </summary>
        public static bool IsActive => map != null && map.enabled;
        public static IReadOnlyList<Item> Items { get { Ensure(); return items; } }
        public static bool IsRebinding => rebind != null;
        public static string LoadedFrom { get; private set; } = "";

        /// <summary>기본 바인딩의 근거 (축 배치). 처음 쓰이기 전에 부르면 그 설정으로 만듦.</summary>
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
        //  액션 · 기본 바인딩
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
                items.Add(new Item { action = action, label = label, group = "비행 축", isAxis = true });
                defaultInvert[action] = false;
            }
            // 축 기본값: PilotInputSettings의 물리 축 → 대상
            AddAxisDefault(s.rightX, RightUsage, "stick/x");
            AddAxisDefault(s.rightY, RightUsage, "stick/y");
            AddAxisDefault(s.rightTwist, RightUsage, "{Twist}");
            AddAxisDefault(s.rightSlider, RightUsage, "slider", "throttle");
            AddAxisDefault(s.leftX, LeftUsage, "stick/x");
            AddAxisDefault(s.leftY, LeftUsage, "stick/y");
            AddAxisDefault(s.leftTwist, LeftUsage, "{Twist}");
            AddAxisDefault(s.leftSlider, LeftUsage, "slider", "throttle");
            // 순항 쓰로틀: 왼손 베이스 슬라이더 (최고속 슬라이더와 같은 물리 축 — Cruise에선 쓰로틀로 씀)
            AddPaths(map.FindAction(CruiseThrottle), LeftUsage, "slider", "throttle");

            foreach (var action in ButtonActions)
            {
                var a = map.AddAction(action, InputActionType.Button);
                var e = KeyBindings.Get(action);
                items.Add(new Item
                {
                    action = action, label = e?.description ?? action, isAxis = false,
                    group = action.StartsWith("Fbw") ? "FBW 모드 · 보조 레이어" : action.StartsWith("Radial") ? "FBW 선택 메뉴 (왼손)"
                        : IsDigitalMove(action) ? "이동 — HOTAS (햇 · 버튼 디지털 이동, 후진)" : "무기 · 기타",
                });
                foreach (var tok in KeyBindings.Hotas(action))
                {
                    var p = TokenToPath(tok);
                    if (p != null) a.AddBinding(p);
                }
                if (a.bindings.Count == 0) a.AddBinding("");   // 빈 자리 (리바인딩 대상)
            }
            // FBW 선택 메뉴 햇: 왼손 상단 햇 전체 (Vector2)
            var hatAction = map.AddAction(RadialMenuHat, InputActionType.Value);
            hatAction.expectedControlType = "Dpad";
            hatAction.AddBinding($"<Joystick>{{{LeftUsage}}}/hat");
            items.Insert(items.FindIndex(i => i.action == KeyBindings.RadialMenuToggle) + 1,
                new Item { action = RadialMenuHat, label = "FBW 선택 메뉴 햇 (▲▼ 이동 · ▶ 선택 · ◀ 뒤로)", group = "FBW 선택 메뉴 (왼손)", isHat = true });

            foreach (var kv in defaultInvert) invert[kv.Key] = kv.Value;
            foreach (var a in map.actions) FixBindingIds(a);
        }

        /// <summary>
        /// 바인딩 ID를 "동작 이름 + 순서"로 고정 — 코드로 만든 바인딩은 실행마다 새 GUID라서,
        /// ID로만 찾는 LoadBindingOverridesFromJson이 지난번 저장분을 못 찾게 됨.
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
            if (a.bindings.Count == 0) defaultInvert[action] = b.invert;   // 첫 물리 축의 반전을 기본값으로
            AddPaths(a, hand, controls);
        }

        static void AddPaths(InputAction a, string hand, params string[] controls)
        {
            foreach (var c in controls) a.AddBinding($"<Joystick>{{{hand}}}/{c}");
        }

        /// <summary>keybindings.json 토큰 → 경로. "R1" = 오른손 트리거, "L5" = 왼손 button5, "RHatUp" = 오른손 햇 위.</summary>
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
        //  읽기 (HotasDuoSource)
        // ─────────────────────────────────────────────
        public static bool IsSlider(string action) => SliderAxes.Contains(action);

        static bool IsDigitalMove(string action) =>
            action == KeyBindings.ReverseThrottle || action == KeyBindings.StrafeLeft || action == KeyBindings.StrafeRight
            || action == KeyBindings.Up || action == KeyBindings.Down;

        // ── HOTAS 옵션 (JSON 저장) ──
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
        /// 앞으로만 쓰로틀: 레버 값(-1 맨 아래 … +1 맨 위, Invert 적용 뒤) → 전진 0..1, 후진이면 음수.
        /// 맨 아래 deadzone 안은 0 (정지).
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
        /// FBW 선택 메뉴가 이 동작의 컨트롤을 가로챔: 토글 버튼과 같은 컨트롤(늘), 메뉴가 열려 있으면 메뉴 햇과 같은 햇.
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
                        if (p == o) return true;   // 같은 컨트롤이거나 그 하위 (hat/up ⊂ hat)
            return false;
        }

        // ─────────────────────────────────────────────
        //  설정 변경 (UI) — 모두 자동 저장
        // ─────────────────────────────────────────────
        public static void SetInvert(string action, bool value)
        {
            Ensure();
            invert[action] = value;
            Save();
        }

        /// <summary>좌우 장치 지정 저장 (HotasDuoSource.AssignHand가 부름).</summary>
        public static void SetHand(HosasHand hand, string stableId, int rank)
        {
            Ensure();
            if (hand == HosasHand.Right) { RightId = stableId ?? ""; RightRank = rank; }
            else { LeftId = stableId ?? ""; LeftRank = rank; }
            // 같은 장치를 반대 손에도 지정해 둔 상태면 반대 손 지정을 지움 (남은 스틱이 반대 손이 됨)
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
        /// 클릭 리바인딩: 다음에 움직인 조이스틱 컨트롤로 바인딩 0번을 바꾸고 나머지 기본 바인딩은 끔.
        ///   · 좌우 지정된 조이스틱만 후보 (생성 경로에 {LeftHand}/{RightHand} — 손 구분 유지)
        ///   · 떨림 방지: 크기 0.5 넘게 움직여야 함 (시작할 때 이미 기울어 있던 축은 더 움직여야 함)
        ///   · 버튼 동작: 스틱 축 · 트위스트 · 베이스 쓰로틀 슬라이더 제외 / 축 동작: 버튼 · 햇 제외
        ///   · Esc = 취소
        /// done(true = 바뀜).
        /// </summary>
        public static bool StartRebind(string action, Action<bool> done)
        {
            CancelRebind();
            var a = Map.FindAction(action);
            if (a == null) { done?.Invoke(false); return false; }
            bool hat = a.expectedControlType == "Dpad";
            bool axis = !hat && a.type == InputActionType.Value;
            bool wasEnabled = map.enabled;
            map.Disable();   // 리바인딩 중엔 액션이 꺼져 있어야 함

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
                    for (int i = 1; i < a.bindings.Count; i++) a.ApplyBindingOverride(i, "");   // 나머지 기본 바인딩 끔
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

        /// <summary>잡힌 컨트롤 → "&lt;Joystick&gt;{RightHand}/button3" (그 장치의 손 태그 포함).</summary>
        static string GeneratePath(InputControl c)
        {
            string hand = HandOf(c.device);
            if (hand == null) return null;   // (후보 제한 때문에 오지 않음)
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

        /// <summary>UI 표시: "오른손 Button 3 / 오른손 Hat Up" (꺼진 바인딩 · 빈 자리는 빼고).</summary>
        public static string Describe(string action)
        {
            var a = Map.FindAction(action);
            if (a == null) return "-";
            var parts = new List<string>();
            for (int i = 0; i < a.bindings.Count; i++)
            {
                string p = a.bindings[i].effectivePath;
                if (string.IsNullOrEmpty(p)) continue;
                string hand = p.Contains("{" + RightUsage + "}") ? "오른손 " : p.Contains("{" + LeftUsage + "}") ? "왼손 " : "";
                string ctl = InputControlPath.ToHumanReadableString(p, InputControlPath.HumanReadableStringOptions.OmitDevice);
                string s = hand + ctl;
                if (!parts.Contains(s)) parts.Add(s);
            }
            return parts.Count > 0 ? string.Join(" / ", parts) : "(없음)";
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
                note = "HOSAS 바인딩 (게임 안 F1 메뉴에서 바꿈). rightStick/leftStick = 장치 ID, rank = 같은 ID 중 연결 순서. " +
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
                Debug.LogWarning($"[HOSAS] {FilePath} 저장 실패: {ex.Message}");
            }
            Changed?.Invoke();
        }

        /// <summary>파일이 있으면 읽음 (없으면 기본값 — 좌우 지정은 예전 F9 저장값을 이어받음).</summary>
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
                    RightId = PlayerPrefsSafe.GetString(HotasDuoSource.RightIdPref);   // 예전 F9 지정
                    if (int.TryParse(PlayerPrefsSafe.GetString(HotasDuoSource.RightRankPref), out int r)) RightRank = r;
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[HOSAS] {FilePath} 읽기 실패 — 기본 바인딩 사용: {ex.Message}");
            }
            Changed?.Invoke();
        }

        /// <summary>테스트용: 모두 버리고 다음 사용 때 새로 만듦.</summary>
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
