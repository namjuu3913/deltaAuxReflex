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
    /// HOSAS bindings: separating two sticks of the same model into left/right, default bindings, JSON save/load.
    /// Uses a temporary path instead of the real file and only virtual joysticks (real sticks · user settings are untouched).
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
            // so virtual device input arrives even without window focus (batch runs · clicking another window)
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

        /// <summary>Sets control values via a device state event (works for bit fields like triggers) → processed immediately.</summary>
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
            Assert.IsNotNull(HosasBindings.Map.FindAction(KeyBindings.FbwLayerUp), "FBW layer button");
            Assert.IsTrue(HosasBindings.GetInvert(HosasBindings.Pitch), "right-hand Y → Pitch inverted (PilotInputSettings default)");
            Assert.IsFalse(HosasBindings.GetInvert(HosasBindings.Roll));
        }

        [Test]
        public void SameModelSticks_LeftAndRightDoNotCrossTalk()
        {
            var right = Stick(HosasBindings.RightUsage);
            var left = Stick(HosasBindings.LeftUsage);
            HosasBindings.Map.Enable();

            Set(left.trigger, 1f);
            Assert.IsFalse(HosasBindings.Held(KeyBindings.Shoot), "left-hand trigger must not leak into right-hand fire");
            Assert.IsTrue(HosasBindings.Held(KeyBindings.Boost), "left-hand trigger = boost (L1)");
            Set(left.trigger, 0f);

            Set(right.trigger, 1f);
            Assert.IsTrue(HosasBindings.Held(KeyBindings.Shoot));
            Assert.IsFalse(HosasBindings.Held(KeyBindings.Boost));
            Set(right.trigger, 0f);

            Set(left.stick, new Vector2(0.8f, 0f));
            Assert.AreEqual(0.8f, HosasBindings.ReadAxis(HosasBindings.Strafe), 0.05f, "left-hand X = Strafe");
            Assert.AreEqual(0f, HosasBindings.ReadAxis(HosasBindings.Roll), 0.01f, "does not reach right-hand X (Roll)");
        }

        [Test]
        public void Overrides_InvertAndHands_RoundTripThroughJson()
        {
            var shoot = HosasBindings.Map.FindAction(KeyBindings.Shoot);
            shoot.ApplyBindingOverride(0, "<Joystick>{LeftHand}/button5");
            HosasBindings.SetInvert(HosasBindings.Yaw, true);           // save (including the override above)
            HosasBindings.SetHand(HosasHand.Left, "Thrustmaster|T.16000M|", 1);
            Assert.IsTrue(File.Exists(path));

            HosasBindings.ResetForTests();                               // as if restarted
            Assert.AreEqual("<Joystick>{LeftHand}/button5",
                HosasBindings.Map.FindAction(KeyBindings.Shoot).bindings[0].effectivePath, "rebinding survives a restart (fixed binding ID)");
            Assert.IsTrue(HosasBindings.GetInvert(HosasBindings.Yaw));
            Assert.AreEqual("Thrustmaster|T.16000M|", HosasBindings.LeftId);
            Assert.AreEqual(1, HosasBindings.LeftRank);
            StringAssert.Contains("Left", HosasBindings.Describe(KeyBindings.Shoot));

            HosasBindings.ResetAll();
            Assert.AreEqual("<Joystick>{RightHand}/trigger", HosasBindings.Map.FindAction(KeyBindings.Shoot).bindings[0].effectivePath);
            Assert.IsFalse(HosasBindings.GetInvert(HosasBindings.Yaw));
            Assert.AreEqual("Thrustmaster|T.16000M|", HosasBindings.LeftId, "Reset All keeps the hand assignment");
        }

        [Test]
        public void HotasThrottle_ForwardOnlyWithReverse_MapsLever()
        {
            Assert.AreEqual(0f, HosasBindings.ForwardThrottle(-1f, false), 1e-4f, "bottom = stop");
            Assert.AreEqual(0f, HosasBindings.ForwardThrottle(-0.95f, false), 1e-4f, "bottom deadzone");
            Assert.AreEqual(1f, HosasBindings.ForwardThrottle(1f, false), 1e-4f, "top = full forward");
            Assert.AreEqual(0.5f, HosasBindings.ForwardThrottle(0f, false), 0.03f, "middle = half");
            Assert.AreEqual(-1f, HosasBindings.ForwardThrottle(1f, true), 1e-4f, "reverse button → same magnitude backward");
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
                Assert.IsNotNull(HosasBindings.Map.FindAction(a), a + " — hat · button digital translation can be bound");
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
            Assert.AreEqual("", HosasBindings.RightId, "one device cannot be both hands");
        }
    }
}
