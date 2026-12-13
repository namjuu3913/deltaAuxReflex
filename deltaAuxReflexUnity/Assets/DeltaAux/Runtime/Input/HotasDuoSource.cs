using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;

namespace DeltaAux.Input
{
    /// <summary>
    /// Thrustmaster T.16000M FCS Space Sim Duo (스틱 2개) 또는 일반 HID 조이스틱 1~2개 — HOSAS.
    ///
    /// 어떤 조이스틱을 쓰나: 키보드 수신기 · 페달 진동 장치처럼 조이스틱으로 보고하는 다른 장치가 많아서
    ///   · 이름이 PilotInputSettings.hotasAllowProducts(기본 T.16000M · Thrustmaster)에 맞는 장치만 자동 사용
    ///   · 그 밖의 장치는 손 지정(F1 메뉴의 [왼손/오른손 스틱 지정] 또는 F9) 때 그 장치 버튼을 누르면 허용 — 저장됨
    ///
    /// 왼손 / 오른손: 같은 모델 2대는 장치 정보로 구분이 안 될 수 있어서
    ///   · 지정한 장치의 ID(시리얼) + 같은 ID 중 연결 순서(deviceId 순위)를 hosas_bindings.json에 저장
    ///     (같은 USB 포트에 꽂아 두면 다음 실행에도 유지. 좌우가 바뀌면 다시 지정)
    ///   · 지정된 장치에 Input System usage 태그 LeftHand / RightHand를 붙이고, HOSAS 액션 바인딩은 모두
    ///     "&lt;Joystick&gt;{RightHand}/..."처럼 손을 포함 → 같은 모델이어도 왼손 입력이 오른손 액션에 섞이지 않음
    ///   · 지정이 없으면 연결 순서 첫 번째 = 오른손. 스틱이 1개면 오른손(회전)으로.
    ///
    /// 축 · 버튼 배치는 HosasBindings (게임 안 F1 메뉴로 클릭 리바인딩, Invert). 기본값은 PilotInputSettings 축 배치 +
    /// keybindings.json "hotas" 열. 각 축은 처음 값에서 한 번 움직이기 전까지 0 (가만히 있어도 값을 보내는 축 방지).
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
        /// <summary>손 지정 대기 중 (그 손 스틱의 아무 버튼이나 누르면 확정).</summary>
        public bool Identifying => pairing != null;
        public HosasHand? Pairing => pairing;

        /// <summary>손 지정이 끝남 (손, 장치).</summary>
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

        /// <summary>예전 F9: 다음에 버튼을 누른 조이스틱을 오른손으로.</summary>
        public void BeginIdentify() => BeginPairing(HosasHand.Right);

        /// <summary>다음에 아무 버튼이나 눌린 조이스틱을 그 손으로 지정 (연결된 모든 조이스틱 대상 — 허용 목록 밖 장치도).</summary>
        public void BeginPairing(HosasHand hand) => pairing = hand;

        public void CancelPairing() => pairing = null;

        /// <summary>저장된 좌우 지정과 허용 목록을 지운다.</summary>
        public void ClearIdentity()
        {
            PlayerPrefsSafe.Delete(RightIdPref);
            PlayerPrefsSafe.Delete(AcceptedPref);
            PlayerPrefsSafe.Delete(RightRankPref);
            HosasBindings.ClearHands();
            Reassign();
        }

        /// <summary>자동 허용(이름) 또는 손 지정으로 허용된 장치인가.</summary>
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
            guards.Clear();   // 바인딩이 바뀌면 정지값 보호 다시
        }

        /// <summary>장치 → 손 지정 · 저장 (UI · 테스트에서도 직접 부를 수 있음).</summary>
        public void AssignHand(InputDevice j, HosasHand hand)
        {
            Accept(j);
            HosasBindings.SetHand(hand, StableId(j), RankOf(j));
            if (hand == HosasHand.Right)
            {
                PlayerPrefsSafe.SetString(RightIdPref, StableId(j));       // 예전 저장 위치도 맞춰 둠
                PlayerPrefsSafe.SetString(RightRankPref, RankOf(j).ToString());
            }
            Reassign();
            Debug.Log($"[HOTAS] {(hand == HosasHand.Right ? "오른손" : "왼손")} 스틱 지정: {Describe(j)} ({StableId(j)}, 같은 ID 중 {RankOf(j) + 1}번째)");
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

            sticks.Sort((a, b) => a.deviceId.CompareTo(b.deviceId));   // 연결 순서
            int ri = Find(sticks, HosasBindings.RightId, HosasBindings.RightRank);
            int li = Find(sticks, HosasBindings.LeftId, HosasBindings.LeftRank);
            if (li == ri) li = -1;
            if (sticks.Count == 1) { ri = 0; li = -1; }   // 스틱 1개 = 오른손 (회전)
            if (ri < 0) ri = FirstOther(sticks.Count, li);    // 오른손 지정 없음: 왼손이 아닌 첫 스틱
            if (li < 0 && sticks.Count > 1) li = FirstOther(sticks.Count, ri);

            right = new StickReader(sticks[ri]);
            SetHandUsage(sticks[ri], HosasBindings.RightUsage);
            if (li >= 0 && li != ri)
            {
                left = new StickReader(sticks[li]);
                SetHandUsage(sticks[li], HosasBindings.LeftUsage);
            }
            guards.Clear();
            Debug.Log($"[HOTAS] 오른손 = {Describe(right.Device)}" + (left != null ? $", 왼손 = {Describe(left.Device)}" : " (스틱 1개)")
                      + (left != null && SameId(right.Device, left.Device) ? "  — 두 스틱 ID가 같음: 연결 순서로 구분, 좌우가 반대면 F1 메뉴에서 지정" : ""));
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

        /// <summary>저장된 손 찾기 (sticks = 연결 순서로 정렬). id 없음 · 못 찾음 = -1.</summary>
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
        /// 저장된 오른손 찾기 (sticks는 연결 순서로 정렬된 상태). savedId = 오른손 ID,
        /// savedRank = 같은 ID인 스틱들 중 몇 번째인지 (ID가 같은 스틱이 여럿일 때만 의미). 못 찾으면 0.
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

        /// <summary>같은 ID인 스틱들 중 d가 연결 순서로 몇 번째인지.</summary>
        static int RankOf(InputDevice d)
        {
            int rank = 0;
            foreach (var j in Joystick.all)
                if (j != d && j.added && StableId(j) == StableId(d) && j.deviceId < d.deviceId) rank++;
            return rank;
        }

        static bool SameId(InputDevice a, InputDevice b) => StableId(a) == StableId(b);

        static string Describe(InputDevice d) => $"{d.displayName} #{d.deviceId}";

        /// <summary>재연결·재실행해도 같은 값이 나오는 장치 ID (시리얼이 있으면 시리얼).</summary>
        public static string StableId(InputDevice d)
        {
            var desc = d.description;
            return $"{desc.manufacturer}|{desc.product}|{desc.serial}";
        }

        /// <summary>손 지정 대기 중이면 버튼이 눌린 조이스틱을 찾아 지정. 입력이 멈춘 동안(UI)에도 부름.</summary>
        public void UpdatePairing()
        {
            if (pairing == null) return;
            foreach (var j in Joystick.all)
            {
                foreach (var c in j.allControls)
                {
                    if (c is not ButtonControl b || b.synthetic || !b.wasPressedThisFrame) continue;
                    if (b.parent is StickControl) continue;   // 스틱 기울임은 버튼이 아님
                    var hand = pairing.Value;
                    pairing = null;
                    AssignHand(j, hand);
                    return;
                }
            }
        }

        // 정지값 보호: 액션마다 처음 읽은 값에서 한 번 0.15 넘게 움직이기 전까지 0 / 슬라이더 -1..1 장치 감지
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

        /// <summary>센터 복귀 축: 정지값 보호 → Invert → 데드존 · expo.</summary>
        float StickAxis(string action)
        {
            float v = HosasBindings.ReadAxis(action);
            if (!Guarded(action, v, out _)) return 0f;
            if (HosasBindings.GetInvert(action)) v = -v;
            return PilotCommand.Shape(v, s.hotasDeadzone, s.hotasExpo);
        }

        /// <summary>슬라이더 축 → -1..1 (0..1 장치는 펼침) → Invert. 아직 안 움직였으면 false.</summary>
        bool SliderAxis(string action, out float v)
        {
            v = HosasBindings.ReadAxis(action);
            if (!Guarded(action, v, out var g)) return false;
            if (v < -0.01f) g.signed = true;
            v = g.signed ? Mathf.Clamp(v, -1f, 1f) : Mathf.Clamp01(v) * 2f - 1f;
            if (HosasBindings.GetInvert(action)) v = -v;
            return true;
        }

        /// <summary>UI 표시용: 지금 그 축이 비행에 들어가는 값 (보호 · 반전 · 데드존 반영). 슬라이더는 -1..1.</summary>
        public float PreviewAxis(string action)
        {
            if (HosasBindings.IsSlider(action)) return SliderAxis(action, out float v) ? v : 0f;
            if (action == HosasBindings.Surge && HosasBindings.Throttle == ThrottleMode.ForwardOnlyWithReverse)
                return SliderAxis(action, out float lever) ? HosasBindings.ForwardThrottle(lever, ReverseOn) : 0f;
            return StickAxis(action);
        }

        /// <summary>앞으로만 쓰로틀 모드의 후진 상태 (후진 버튼 Hold = 누르는 동안, Toggle = 눌러서 켜고 끔).</summary>
        public bool ReverseOn { get; private set; }

        void UpdateReverse()
        {
            if (HosasBindings.Reverse == ReverseMode.Toggle)
            {
                if (Pressed(KeyBindings.ReverseThrottle)) ReverseOn = !ReverseOn;
            }
            else ReverseOn = Held(KeyBindings.ReverseThrottle);
        }

        /// <summary>버튼 읽기 — FBW 선택 메뉴가 가로챈 컨트롤(열린 동안의 햇, 토글 버튼)은 무시.</summary>
        static bool Held(string a) => HosasBindings.Held(a) && !HosasBindings.CapturedByRadial(a);
        static bool Pressed(string a) => HosasBindings.Pressed(a) && !HosasBindings.CapturedByRadial(a);

        public void Read(ref PilotCommand cmd, float dt)
        {
            UpdatePairing();
            if (pairing != null || right == null) return;   // 지정 중엔 입력을 쓰지 않음 (누른 버튼이 사격으로 새지 않게)

            // ── 축 (HosasBindings: 손 태그 바인딩 + Invert) ──
            cmd.pitch += StickAxis(HosasBindings.Pitch);
            cmd.roll += StickAxis(HosasBindings.Roll);
            cmd.yaw += StickAxis(HosasBindings.Yaw);
            cmd.sway += StickAxis(HosasBindings.Strafe);
            cmd.heave += StickAxis(HosasBindings.Heave);
            if (HosasBindings.Throttle == ThrottleMode.ForwardOnlyWithReverse)
            {
                // HOTAS 쓰로틀 레버: 맨 아래 = 정지, 밀면 전진, 후진 버튼이면 같은 크기로 후진
                UpdateReverse();
                if (SliderAxis(HosasBindings.Surge, out float lever)) cmd.surge += HosasBindings.ForwardThrottle(lever, ReverseOn);
            }
            else cmd.surge += StickAxis(HosasBindings.Surge);
            // 디지털 이동 (HOTAS 쓰로틀 햇 · 버튼): 좌우 · 상하
            cmd.sway += (Held(KeyBindings.StrafeRight) ? 1f : 0f) - (Held(KeyBindings.StrafeLeft) ? 1f : 0f);
            cmd.heave += (Held(KeyBindings.Up) ? 1f : 0f) - (Held(KeyBindings.Down) ? 1f : 0f);
            if (SliderAxis(HosasBindings.CruiseThrottle, out float thr))
            {
                cmd.throttleSliderRaw = thr;
                cmd.hasThrottleSlider = true;
            }
            if (SliderAxis(HosasBindings.SpeedLimit, out float sl))
            {
                cmd.speedLimitAxis = (sl + 1f) * 0.5f;   // 기본 Invert(켜짐) = 앞으로 밀면 빠르게
                cmd.hasSpeedLimitAxis = true;
            }

            // ── 버튼 ──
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

            // ── FBW 모드 · 보조 레이어 ──
            if (Pressed(KeyBindings.FbwModeCruise)) cmd.fbwModeSelect = 1;
            else if (Pressed(KeyBindings.FbwModeNormal)) cmd.fbwModeSelect = 2;
            else if (Pressed(KeyBindings.FbwModeExtreme)) cmd.fbwModeSelect = 3;
            else if (Pressed(KeyBindings.FbwModeBarebone)) cmd.fbwModeSelect = 4;
            cmd.fbwModeCycle |= Pressed(KeyBindings.FbwModeCycle);
            if (Pressed(KeyBindings.FbwLayerUp)) cmd.fbwLayerStep += 1;
            if (Pressed(KeyBindings.FbwLayerDown)) cmd.fbwLayerStep -= 1;
        }

        /// <summary>연결된 조이스틱의 모든 컨트롤 이름 — 실물 스틱이 오면 배치 확인용.</summary>
        public static string DescribeDevices()
        {
            var sb = new StringBuilder();
            if (Joystick.all.Count == 0) sb.AppendLine("(조이스틱 없음)");
            foreach (var j in Joystick.all)
            {
                sb.AppendLine($"{j.displayName}  id={j.deviceId}  layout={j.layout}  key={StableId(j)}");
                foreach (var c in j.allControls)
                    if (!c.synthetic) sb.AppendLine($"    {c.path}  ({c.layout})");
            }
            return sb.ToString();
        }

        /// <summary>조이스틱 하나에서 축·버튼·햇 읽기. HID 자동 레이아웃 이름에 맞춤.</summary>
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

            // 정지값 보호: 축마다 처음 읽은 값에서 한 번 움직이기(0.15) 전까지는 0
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
            /// <summary>햇 방향 (-1..1, 없으면 0) — 콕핏 가상 조이스틱 표시용.</summary>
            public Vector2 Hat => hat != null ? hat.ReadValue() : Vector2.zero;
            /// <summary>트리거 눌림 정도 0..1.</summary>
            public float TriggerValue => buttons[1] != null ? buttons[1].ReadValue() : 0f;

            /// <summary>디버그 표시용 원시 값 (정지값 보호 전).</summary>
            public string RawAxes()
            {
                float x = Device.stick != null ? Device.stick.x.ReadValue() : 0f, y = Device.stick != null ? Device.stick.y.ReadValue() : 0f;
                string tw = twist != null ? $"{twist.ReadValue():+0.00;-0.00}" : "없음";
                string sl = slider != null ? $"{slider.ReadValue():0.00}" : "없음";
                Vector2 h = hat != null ? hat.ReadValue() : Vector2.zero;
                return $"X {x:+0.00;-0.00}  Y {y:+0.00;-0.00}  twist {tw}  slider {sl}  hat {h.x:0},{h.y:0}";
            }

            /// <summary>슬라이더 0..1 (아직 안 움직였으면 -1). 장치가 -1..1로 보고하면 자동으로 감지해 변환.</summary>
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
            /// 슬라이더 -1..1 (반전 없음). 아직 안 움직였으면 false (정지값 보호).
            /// 장치가 0..1로 보고하면 -1..1로 펼침 (음수 값이 한 번이라도 오면 -1..1 장치로 봄).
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

            /// <summary>햇이 이번 프레임에 dir 방향으로 새로 눌렸는가 (4방향).</summary>
            public bool HatPressed(Vector2 dir)
            {
                if (hat == null) return false;
                SampleHat();
                return hatNow == dir && prevHat != dir;
            }

            /// <summary>햇을 dir 방향으로 누르고 있음.</summary>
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

    /// <summary>PlayerPrefs는 환경에 따라 예외가 날 수 있어 감싸 둠. 좌우 지정 같은 편의 설정 전용.</summary>
    static class PlayerPrefsSafe
    {
        public static string GetString(string key)
        {
            try { return PlayerPrefs.GetString(key, ""); } catch { return ""; }
        }

        public static void SetString(string key, string value)
        {
            try { PlayerPrefs.SetString(key, value); PlayerPrefs.Save(); } catch { /* 저장 실패해도 동작엔 지장 없음 */ }
        }

        public static void Delete(string key)
        {
            try { PlayerPrefs.DeleteKey(key); } catch { }
        }
    }
}
