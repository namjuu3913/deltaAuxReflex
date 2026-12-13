using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.InputSystem;

namespace DeltaAux.Input
{
    /// <summary>
    /// 키 배치 한 곳 — 프로젝트 폴더(빌드면 실행 파일 옆)의 <b>keybindings.json</b>을 고치면 된다.
    /// 처음 실행할 때 기본 배치로 파일을 만들어 두므로, 그 파일을 열어 원하는 줄만 바꾸고 재생을 다시 시작.
    /// (에디터 메뉴: DeltaAux → Input → Open Key Bindings / Reset Key Bindings)
    ///
    /// 한 줄 = 동작 하나, 장치별 목록 (여러 개면 아무거나 눌러도 됨, 빈 목록 = 그 장치에선 안 씀):
    ///   keyboardMouse : "q" · "shift" · "space" · "f1" · "1" · "leftCtrl" (키 이름 = Input System 키 이름)
    ///                   "mouse:left" · "mouse:right" · "mouse:middle" · "mouse:forward" · "mouse:back"
    ///                   또는 Input System 경로 그대로 ("&lt;Keyboard&gt;/numpad5", "&lt;Gamepad&gt;/buttonSouth" …)
    ///   hotas         : "R1"~"R16" 오른손 스틱 버튼, "L1"~"L16" 왼손, "RHatUp/Down/Left/Right" · "LHatUp" … 햇
    ///                   (T.16000M: 1 트리거 · 2 엄지 옆 · 3 헤드 왼쪽 · 4 헤드 오른쪽 · 5~16 베이스)
    ///   xr            : "RightTrigger" · "RightGrip" · "RightPrimary"(A) · "RightSecondary"(B) · "RightStickClick",
    ///                   "LeftTrigger" · "LeftGrip" · "LeftPrimary"(X) · "LeftSecondary"(Y) · "LeftStickClick" 또는 경로
    /// 축(스틱 · 마우스 시점 · 휠)은 그대로 — HOTAS 축 배치는 PilotInputSettings 에셋에서.
    /// 알 수 없는 동작 이름 · 파일 오류는 콘솔에 경고하고 그 줄만 기본값을 쓴다.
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

        // 동작 이름 (코드에서 쓰는 상수)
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

        /// <summary>기본 배치 (예전 하드코딩 값과 같음 + 채프/플레어).</summary>
        public static Entry[] Defaults() => new[]
        {
            E(RollLeft, "롤 왼쪽", A("q")),
            E(RollRight, "롤 오른쪽", A("e")),
            E(StrafeLeft, "왼쪽 이동", A("a")),
            E(StrafeRight, "오른쪽 이동", A("d")),
            E(Down, "아래 이동", A("ctrl")),
            E(Up, "위 이동", A("space")),
            E(Backward, "뒤 이동", A("s")),
            E(Forward, "앞 이동", A("w")),
            E(Boost, "부스트 (누르고 있기 + 방향)", A("shift"), A("L1"), A("LeftTrigger")),
            E(Shoot, "사격 (락온 버튼 중) / 에너지 검", A("mouse:left"), A("R1"), A("RightTrigger")),
            E(LockOn, "락온 · 발사 모드 (누르고 있기)", A("mouse:right"), A("R3"), A("RightGrip")),
            E(GazeAim, "시선 조준 (누르고 있기)", A("mouse:forward", "alt"), A("L2"), A("LeftStickClick")),
            E(FireMissile, "미사일 발사", A("mouse:middle", "f"), A("R2"), A("RightPrimary")),
            E(AiPriority, "AI 우선순위 요청", A("mouse:back", "t"), A("R4"), A("RightSecondary")),
            E(VoicePtt, "음성 명령 PTT (누르고 있는 동안 송신)", A("v")),
            E(Reload, "레일건 재장전", A("r"), A("L5"), A("LeftSecondary")),
            E(ToggleDebug, "디버그 · 튜닝 패널", A("backslash"), A("L4"), A("RightStickClick")),
            E(RadialMenuToggle, "FBW 선택 메뉴 열기/닫기 (기동 모드 · AI 레이어 수직 목록, 한 번 누르기)", A("tab"), A("L3")),
            E(RadialHatUp, "FBW 메뉴 위 (키보드 대체 — 조이스틱은 왼손 햇)", A("upArrow")),
            E(RadialHatDown, "FBW 메뉴 아래", A("downArrow")),
            E(RadialHatLeft, "FBW 메뉴 뒤로", A("leftArrow")),
            E(RadialHatRight, "FBW 메뉴 선택", A("rightArrow")),
            E(Weapon1, "무기 1 발칸", A("1"), A("RHatUp")),
            E(Weapon2, "무기 2 레일건", A("2"), A("RHatRight")),
            E(Weapon3, "무기 3 미사일", A("3"), A("RHatDown")),
            E(WeaponCannon, "무기 4 120 mm 활강포", A("4"), A("RHatLeft")),
            E(WeaponNext, "다음 무기", A(), A(), A("LeftPrimary")),
            E(SpeedUp, "최대 속도 +10 (마우스 휠도 됨)", A(), A("LHatUp")),
            E(SpeedDown, "최대 속도 -10", A(), A("LHatDown")),
            E(FbwModeCycle, "FBW 모드 순환 (Cruise → Normal → Extreme → Barebone)", A("m")),
            E(FbwModeCruise, "FBW 모드: Cruise", A()),
            E(FbwModeNormal, "FBW 모드: Normal", A()),
            E(FbwModeExtreme, "FBW 모드: Extreme", A()),
            E(FbwModeBarebone, "FBW 모드: Barebone", A()),
            E(FbwLayerUp, "AI 레이어 올림 (L1 NONE → L2 LLM → L3 LLM+NIL)", A("pageUp")),
            E(FbwLayerDown, "AI 레이어 내림 (L3 → L2 → L1)", A("pageDown")),
            E(ReverseThrottle, "쓰로틀 후진 (HOTAS: 앞으로만 쓰로틀 모드에서 누르는 동안/토글)", A()),
            E(Chaff, "채프 투하", A("c"), A("LHatLeft")),
            E(Flare, "플레어 투하", A("x"), A("LHatRight")),
            E(MockCalm, "Bio 목업 CALM", A("backquote")),
            E(MockFocus, "Bio 목업 FOCUS", A("f2")),
            E(MockPanic, "Bio 목업 PANIC", A("f3")),
            E(ReleaseCursor, "마우스 커서 풀기 (클릭하면 다시 잡음)", A("escape")),
            E(XrStickAlt, "VR: 누르는 동안 왼 스틱 = 롤 · 상하", A(), A(), A("LeftGrip")),
            E(MissileCursor, "미사일 커서 모드 (누르는 동안, 데스크톱)", A("alt")),
            E(ThreatOverlay, "위협 목록 화면 표시", A("f4")),
            E(SpawnEnemies, "적 스폰", A("f5")),
            E(ToggleAi, "AI 개입 켜기/끄기", A("f6")),
            E(Recenter, "VR 좌석 · 모니터 중심 다시 맞춤", A("f7")),
            E(InputDebug, "입력 디버그 표시", A("f8")),
            E(RebindMenu, "HOSAS 바인딩 메뉴 열기/닫기 (손 지정 · 클릭 리바인딩)", A("f1")),
            E(HotasIdentify, "HOTAS 오른손 스틱 지정 (그 뒤 아무 버튼)", A("f9")),
            E(HotasDump, "HOTAS 컨트롤 목록 콘솔 출력", A("f10")),
            E(SessionSummary, "세션 요약 출력", A("f11")),
            E(TestLaunchIr, "시험 발사: IR 단거리", A("7")),
            E(TestLaunchArh, "시험 발사: ARH 중거리", A("8")),
            E(TestLaunchSam, "시험 발사: 대형 SAM", A("9")),
            E(TestClear, "시험 미사일 전부 제거", A("0")),
            E(TerrainDebug, "지형 부하 진단: 나무 · 풀 · 지형 차례로 끄기 + GPU 시간 표시", A("f12")),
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

        /// <summary>파일 읽기 (없으면 기본값으로 만들어 둠). 빠진 동작은 기본값으로 채움.</summary>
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
                    Entry legacyMissile = null;   // 레이저가 빠지기 전 파일: Weapon3 = 레이저, Weapon4 = 미사일
                    foreach (var e in data.bindings)
                    {
                        if (e == null || string.IsNullOrEmpty(e.action)) continue;
                        if (e.action == LegacyWeapon4) { legacyMissile = e; continue; }
                        if (!table.ContainsKey(e.action))
                        {
                            Debug.LogWarning($"[KeyBindings] {FileName}: 알 수 없는 동작 \"{e.action}\" — 무시");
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
                        // 무기 3 = 미사일: 옛 무기 3(레이저) 키 + 옛 무기 4(미사일) 키 둘 다 미사일 선택으로 (쓰던 키 그대로 동작)
                        var w3 = table[Weapon3];
                        w3.description = Get(Weapon3, Defaults()).description;
                        w3.keyboardMouse = Union(w3.keyboardMouse, legacyMissile.keyboardMouse);
                        w3.hotas = Union(w3.hotas, legacyMissile.hotas);
                        w3.xr = Union(w3.xr, legacyMissile.xr);
                        missing = true;   // 다시 써서 Weapon4 줄을 지움
                        Debug.Log($"[KeyBindings] 레이저 제거 — 무기 3 = 미사일, 옛 무기 4 키를 무기 3에 합침 ({FileName})");
                    }
                    // 무기 4 = 120 mm 활강포: 옛 미사일 합치기로 무기 3에 들어간 키 4 · 오른손 햇 왼쪽을 포로 옮김 (한 번)
                    if (!seen.Contains(WeaponCannon))
                    {
                        var w3 = table[Weapon3];
                        int kb = w3.keyboardMouse.Length, ho = w3.hotas.Length;
                        w3.keyboardMouse = Array.FindAll(w3.keyboardMouse, k => !string.Equals(k, "4", StringComparison.OrdinalIgnoreCase));
                        w3.hotas = Array.FindAll(w3.hotas, k => !string.Equals(k, "RHatLeft", StringComparison.OrdinalIgnoreCase));
                        if (w3.keyboardMouse.Length != kb || w3.hotas.Length != ho)
                            Debug.Log($"[KeyBindings] 무기 4 = 120 mm 활강포 — 무기 3의 키 4 · RHatLeft를 포로 옮김 ({FileName})");
                    }
                    // 원형 메뉴가 왼손 버튼 3 · Tab을 쓰면서: 재장전 L3 → L5, 디버그 패널 Tab → \ (옛 파일 한 번 옮김)
                    if (!seen.Contains(RadialMenuToggle))
                    {
                        if (Replace(table[Reload].hotas, "L3", "L5"))
                            Debug.Log($"[KeyBindings] 왼손 버튼 3 = 원형 메뉴, 재장전은 L5로 옮김 ({FileName})");
                        if (Replace(table[ToggleDebug].keyboardMouse, "tab", "backslash"))
                            Debug.Log($"[KeyBindings] Tab = 원형 메뉴, 디버그 패널은 \\ 키로 옮김 ({FileName})");
                    }
                    // F1이 HOSAS 메뉴가 되면서 Bio CALM은 ` 로 (옛 파일에 F1 CALM이 남아 있으면 한 번 옮김)
                    if (!seen.Contains(RebindMenu) && seen.Contains(MockCalm)
                        && Array.Exists(table[MockCalm].keyboardMouse, k => string.Equals(k, "f1", StringComparison.OrdinalIgnoreCase)))
                    {
                        table[MockCalm].keyboardMouse = A("backquote");
                        Debug.Log($"[KeyBindings] F1 = HOSAS 바인딩 메뉴, Bio CALM은 ` 키로 옮김 ({FileName})");
                    }
                }
                LoadedFrom = path;
                if (missing) Save();   // 새로 생긴 동작(기본값)을 파일에 덧붙임 — 고친 줄은 그대로
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[KeyBindings] {path} 읽기 실패 — 기본 배치 사용: {ex.Message}");
            }
            ClearCache();
        }

        /// <summary>레이저 제거 전 파일의 미사일 선택 동작 이름 (읽을 때 무기 3으로 옮김).</summary>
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

        /// <summary>기본 배치로 파일을 새로 씀 (기존 파일 덮어씀).</summary>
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
                note = "키 배치 — 줄을 고치고 재생을 다시 시작. keyboardMouse: \"q\" \"shift\" \"f1\" \"mouse:left\" 또는 \"<Keyboard>/...\" 경로 / " +
                       "hotas: \"R1\"~\"R16\" \"L1\"~ \"RHatUp\" \"LHatLeft\" / xr: \"RightTrigger\" \"LeftGrip\" \"RightPrimary\"(A) ... 빈 목록 = 안 씀",
                bindings = list.ToArray(),
            };
            try
            {
                File.WriteAllText(FilePath, JsonUtility.ToJson(data, true));
                LoadedFrom = FilePath;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[KeyBindings] {FilePath} 쓰기 실패: {ex.Message}");
            }
            ClearCache();
        }

        static void ClearCache()
        {
            foreach (var a in keyActions.Values) a.Dispose();
            keyActions.Clear();
        }

        public static Entry Get(string action) => Table.TryGetValue(action, out var e) ? e : null;

        /// <summary>키보드 · 마우스 바인딩을 Input System 경로로.</summary>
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
                    default: Debug.LogWarning($"[KeyBindings] 마우스 버튼 \"{t}\" 모름 (left/right/middle/forward/back)"); return null;
                }
            }
            return "<Keyboard>/" + t;
        }

        /// <summary>VR 바인딩을 Input System 경로로.</summary>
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
                if (hand == null || usage == null) { Debug.LogWarning($"[KeyBindings] VR 버튼 \"{t}\" 모름"); continue; }
                yield return $"<XRController>{{{hand}}}/{{{usage}}}";
            }
        }

        /// <summary>HOTAS 토큰 목록 ("R1", "LHatUp" …).</summary>
        public static string[] Hotas(string action) => Get(action)?.hotas ?? new string[0];

        /// <summary>지금 바인딩을 사람이 읽는 문자열로 (HUD · 도움말).</summary>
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
        //  키보드 전용 시스템 키 (디버그 · 시험 — 조종 명령이 아닌 것)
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

        /// <summary>이번 프레임에 눌림 (Update에서).</summary>
        public static bool Pressed(string action) => KeyAction(action).WasPressedThisFrame();

        /// <summary>누르고 있음.</summary>
        public static bool Held(string action) => KeyAction(action).IsPressed();
    }
}
