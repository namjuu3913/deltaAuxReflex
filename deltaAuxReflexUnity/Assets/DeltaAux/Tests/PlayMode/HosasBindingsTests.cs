using System.Collections.Generic;
using System.IO;
using DeltaAux.Input;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;

namespace DeltaAux.Tests
{
    /// <summary>
    /// HOSAS 바인딩: 같은 모델 스틱 2대의 좌우 분리, 기본 바인딩, JSON 저장/불러오기.
    /// 실제 파일 대신 임시 경로, 가상 조이스틱만 씀 (실물 스틱 · 사용자 설정은 건드리지 않음).
    /// </summary>
    public sealed class HosasBindingsTests
    {
        readonly List<InputDevice> devices = new List<InputDevice>();
        string path;
        InputSettings.BackgroundBehavior prevBackground;
        InputSettings.EditorInputBehaviorInPlayMode prevEditorInput;

        [SetUp]
        public void SetUp()
        {
            path = Path.Combine(Application.temporaryCachePath, "hosas_bindings_test.json");
            if (File.Exists(path)) File.Delete(path);
            HosasBindings.FilePathOverride = path;
            HosasBindings.ResetForTests();
            // 창 포커스가 없을 때(배치 실행 · 다른 창 클릭)도 가상 장치 입력이 들어가게
            prevBackground = InputSystem.settings.backgroundBehavior;
            prevEditorInput = InputSystem.settings.editorInputBehaviorInPlayMode;
            InputSystem.settings.backgroundBehavior = InputSettings.BackgroundBehavior.IgnoreFocus;
            InputSystem.settings.editorInputBehaviorInPlayMode = InputSettings.EditorInputBehaviorInPlayMode.AllDeviceInputAlwaysGoesToGameView;
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var d in devices) if (d.added) InputSystem.RemoveDevice(d);
            devices.Clear();
            HosasBindings.ResetForTests();
            HosasBindings.FilePathOverride = null;
            if (File.Exists(path)) File.Delete(path);
            InputSystem.settings.backgroundBehavior = prevBackground;
            InputSystem.settings.editorInputBehaviorInPlayMode = prevEditorInput;
        }

        /// <summary>장치 상태 이벤트로 컨트롤 값 넣기 (트리거 같은 비트 필드도 됨) → 바로 처리.</summary>
        static void Set<T>(InputControl<T> c, T value) where T : struct
        {
            using (StateEvent.From(c.device, out var ep))
            {
                c.WriteValueIntoEvent(value, ep);
                InputSystem.QueueEvent(ep);
            }
            InputSystem.Update();
        }

        Joystick Stick(string usage)
        {
            var j = InputSystem.AddDevice<Joystick>();
            devices.Add(j);
            InputSystem.SetDeviceUsage(j, usage);
            return j;
        }

        [Test]
        public void Defaults_FollowExistingSettingsAndKeyBindings()
        {
            Assert.AreEqual("<Joystick>{RightHand}/trigger", HosasBindings.TokenToPath("R1"));
            Assert.AreEqual("<Joystick>{LeftHand}/button5", HosasBindings.TokenToPath("L5"));
            Assert.AreEqual("<Joystick>{RightHand}/hat/up", HosasBindings.TokenToPath("RHatUp"));
            Assert.IsNull(HosasBindings.TokenToPath("X3"));

            foreach (var it in HosasBindings.Items) Assert.IsNotNull(HosasBindings.Map.FindAction(it.action), it.action);
            Assert.AreEqual("<Joystick>{RightHand}/trigger", HosasBindings.Map.FindAction(KeyBindings.Shoot).bindings[0].path);
            Assert.IsNotNull(HosasBindings.Map.FindAction(KeyBindings.FbwLayerUp), "FBW 레이어 버튼");
            Assert.IsTrue(HosasBindings.GetInvert(HosasBindings.Pitch), "오른손 Y → Pitch 반전 (PilotInputSettings 기본)");
            Assert.IsFalse(HosasBindings.GetInvert(HosasBindings.Roll));
        }

        [Test]
        public void SameModelSticks_LeftAndRightDoNotCrossTalk()
        {
            var right = Stick(HosasBindings.RightUsage);
            var left = Stick(HosasBindings.LeftUsage);
            HosasBindings.Map.Enable();

            Set(left.trigger, 1f);
            Assert.IsFalse(HosasBindings.Held(KeyBindings.Shoot), "왼손 트리거가 오른손 사격으로 새면 안 됨");
            Assert.IsTrue(HosasBindings.Held(KeyBindings.Boost), "왼손 트리거 = 부스트 (L1)");
            Set(left.trigger, 0f);

            Set(right.trigger, 1f);
            Assert.IsTrue(HosasBindings.Held(KeyBindings.Shoot));
            Assert.IsFalse(HosasBindings.Held(KeyBindings.Boost));
            Set(right.trigger, 0f);

            Set(left.stick, new Vector2(0.8f, 0f));
            Assert.AreEqual(0.8f, HosasBindings.ReadAxis(HosasBindings.Strafe), 0.05f, "왼손 X = Strafe");
            Assert.AreEqual(0f, HosasBindings.ReadAxis(HosasBindings.Roll), 0.01f, "오른손 X(Roll)엔 안 들어감");
        }

        [Test]
        public void Overrides_InvertAndHands_RoundTripThroughJson()
        {
            var shoot = HosasBindings.Map.FindAction(KeyBindings.Shoot);
            shoot.ApplyBindingOverride(0, "<Joystick>{LeftHand}/button5");
            HosasBindings.SetInvert(HosasBindings.Yaw, true);           // 저장 (위 오버라이드 포함)
            HosasBindings.SetHand(HosasHand.Left, "Thrustmaster|T.16000M|", 1);
            Assert.IsTrue(File.Exists(path));

            HosasBindings.ResetForTests();                               // 다시 시작한 것처럼
            Assert.AreEqual("<Joystick>{LeftHand}/button5",
                HosasBindings.Map.FindAction(KeyBindings.Shoot).bindings[0].effectivePath, "리바인딩이 재시작 후에도 남음 (고정 바인딩 ID)");
            Assert.IsTrue(HosasBindings.GetInvert(HosasBindings.Yaw));
            Assert.AreEqual("Thrustmaster|T.16000M|", HosasBindings.LeftId);
            Assert.AreEqual(1, HosasBindings.LeftRank);
            StringAssert.Contains("왼손", HosasBindings.Describe(KeyBindings.Shoot));

            HosasBindings.ResetAll();
            Assert.AreEqual("<Joystick>{RightHand}/trigger", HosasBindings.Map.FindAction(KeyBindings.Shoot).bindings[0].effectivePath);
            Assert.IsFalse(HosasBindings.GetInvert(HosasBindings.Yaw));
            Assert.AreEqual("Thrustmaster|T.16000M|", HosasBindings.LeftId, "Reset All은 손 지정은 유지");
        }

        [Test]
        public void HotasThrottle_ForwardOnlyWithReverse_MapsLever()
        {
            Assert.AreEqual(0f, HosasBindings.ForwardThrottle(-1f, false), 1e-4f, "맨 아래 = 정지");
            Assert.AreEqual(0f, HosasBindings.ForwardThrottle(-0.95f, false), 1e-4f, "맨 아래 데드존");
            Assert.AreEqual(1f, HosasBindings.ForwardThrottle(1f, false), 1e-4f, "맨 위 = 최대 전진");
            Assert.AreEqual(0.5f, HosasBindings.ForwardThrottle(0f, false), 0.03f, "가운데 = 절반");
            Assert.AreEqual(-1f, HosasBindings.ForwardThrottle(1f, true), 1e-4f, "후진 버튼 → 같은 크기로 후진");
        }

        [Test]
        public void HotasOptions_RoundTripThroughJson_ResetAllRestores()
        {
            HosasBindings.SetThrottleMode(ThrottleMode.ForwardOnlyWithReverse);
            HosasBindings.SetReverseMode(ReverseMode.Toggle);
            HosasBindings.ResetForTests();
            Assert.AreEqual(ThrottleMode.ForwardOnlyWithReverse, HosasBindings.Throttle);
            Assert.AreEqual(ReverseMode.Toggle, HosasBindings.Reverse);
            foreach (var a in new[] { KeyBindings.ReverseThrottle, KeyBindings.StrafeLeft, KeyBindings.StrafeRight, KeyBindings.Up, KeyBindings.Down })
                Assert.IsNotNull(HosasBindings.Map.FindAction(a), a + " — 햇 · 버튼 디지털 이동 바인딩 가능");
            HosasBindings.ResetAll();
            Assert.AreEqual(ThrottleMode.CenterZero, HosasBindings.Throttle);
            Assert.AreEqual(ReverseMode.Hold, HosasBindings.Reverse);
        }

        [Test]
        public void SameDeviceAssignedToOtherHand_ClearsPreviousHand()
        {
            HosasBindings.SetHand(HosasHand.Right, "A", 0);
            HosasBindings.SetHand(HosasHand.Left, "A", 0);
            Assert.AreEqual("A", HosasBindings.LeftId);
            Assert.AreEqual("", HosasBindings.RightId, "한 장치가 양손일 수는 없음");
        }
    }
}
