using System.Collections;
using DeltaAux.Flight;
using DeltaAux.Hud;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace DeltaAux.Tests
{
    /// <summary>Vertical FBW selector menu state machine (FbwSelectorLogic) + applying via FbwModeController + status display.</summary>
    public sealed class FbwSelectorTests
    {
        static readonly Vector2 Up = Vector2.up, Down = Vector2.down, Left = Vector2.left, Right = Vector2.right, None = Vector2.zero;
        const float Dt = 0.01f;

        /// <summary>Presses the hat once and releases (1 frame pressed + 1 frame released).</summary>
        static SelectorResult Tap(FbwSelectorLogic m, Vector2 dir)
        {
            var r = m.Step(dir, Dt);
            m.Step(None, Dt);
            return r;
        }

        static FbwSelectorLogic Opened(FlightMode mode, AssistLayer layer)
        {
            var m = new FbwSelectorLogic();
            m.Open(mode, layer);
            m.Step(None, Dt);   // clears the ignore of the direction held when opening
            return m;
        }

        [Test]
        public void ListOrder_TopIsSafest()
        {
            CollectionAssert.AreEqual(new[] { FlightMode.Cruise, FlightMode.Normal, FlightMode.Extreme, FlightMode.Barebone }, FbwSelectorLogic.Modes);
            CollectionAssert.AreEqual(new[] { AssistLayer.L3_ActiveAI, AssistLayer.L2_Coop, AssistLayer.L1_Minimal }, FbwSelectorLogic.Layers);
            Assert.AreEqual("L3 LLM+NIL", AssistLayer.L3_ActiveAI.Label());
            Assert.AreEqual("L2 LLM", AssistLayer.L2_Coop.Label());
            Assert.AreEqual("L1 NONE", AssistLayer.L1_Minimal.Label());
        }

        [Test]
        public void Open_FocusesCurrentMode_ThenModeToLayerToApply()
        {
            var m = Opened(FlightMode.Normal, AssistLayer.L2_Coop);
            Assert.AreEqual(SelectorColumn.Mode, m.Column);
            Assert.AreEqual(1, m.Focus, "focused on the current mode (Normal)");

            Tap(m, Down);                                   // Normal → Extreme (down = riskier)
            Assert.AreEqual(FlightMode.Extreme, FbwSelectorLogic.Modes[m.Focus]);
            var r = Tap(m, Right);                          // select Extreme → layer column
            Assert.IsFalse(r.Applies);
            Assert.AreEqual(SelectorColumn.Layer, m.Column);
            Assert.AreEqual(FlightMode.Extreme, m.PendingMode);
            Assert.AreEqual(1, m.Focus, "focused on the current layer (L2) — middle row of the layer column");

            Tap(m, Down);                                   // L2 → L1 (down)
            r = Tap(m, Right);                              // confirm
            Assert.AreEqual(FlightMode.Extreme, r.mode);
            Assert.AreEqual(AssistLayer.L1_Minimal, r.layer);
            Assert.IsTrue(r.closed);
            Assert.IsFalse(m.IsOpen);
        }

        [Test]
        public void VerticalList_ClampsAtEnds_NoWrap()
        {
            var m = Opened(FlightMode.Cruise, AssistLayer.L3_ActiveAI);
            Tap(m, Up);
            Assert.AreEqual(0, m.Focus, "▲ at the top (Cruise) → unchanged (no wrap)");
            for (int i = 0; i < 6; i++) Tap(m, Down);
            Assert.AreEqual(FlightMode.Barebone, FbwSelectorLogic.Modes[m.Focus], "stops at the bottom (Barebone)");
        }

        [Test]
        public void Barebone_HasNoLayer_AppliesImmediately_KeepsLayer()
        {
            var m = Opened(FlightMode.Normal, AssistLayer.L3_ActiveAI);
            Tap(m, Down);
            Tap(m, Down);
            Assert.AreEqual(FlightMode.Barebone, m.PreviewMode);
            Assert.IsFalse(FbwSelectorLogic.HasLayers(m.PreviewMode), "layer column preview = AI OFF");
            var r = Tap(m, Right);
            Assert.AreEqual(FlightMode.Barebone, r.mode);
            Assert.IsFalse(r.layer.HasValue, "Barebone does not change the layer (the remembered layer is kept)");
            Assert.IsTrue(r.closed);
        }

        [Test]
        public void Back_FromLayerReturnsToMode_BackFromModeCancels()
        {
            var m = Opened(FlightMode.Cruise, AssistLayer.L1_Minimal);
            Tap(m, Right);
            Assert.AreEqual(SelectorColumn.Layer, m.Column);
            Assert.AreEqual(2, m.Focus, "L1 = bottom row");
            var r = Tap(m, Left);
            Assert.IsFalse(r.Applies);
            Assert.AreEqual(SelectorColumn.Mode, m.Column);
            Assert.AreEqual(FlightMode.Cruise, FbwSelectorLogic.Modes[m.Focus], "returns focused on the picked mode");
            r = Tap(m, Left);
            Assert.IsTrue(r.closed);
            Assert.IsFalse(r.Applies, "cancel — nothing applied");
            Assert.IsFalse(m.IsOpen);
        }

        [Test]
        public void UpDown_EdgeThenRepeatEvery022s_LeftRight_EdgeOnly()
        {
            var m = Opened(FlightMode.Cruise, AssistLayer.L1_Minimal);
            m.Step(Down, Dt);                               // one row on press
            Assert.AreEqual(1, m.Focus);
            for (float t = 0f; t < 0.21f; t += Dt) m.Step(Down, Dt);
            Assert.AreEqual(1, m.Focus, "no repeat before 0.22 s");
            for (float t = 0f; t < 0.03f; t += Dt) m.Step(Down, Dt);
            Assert.AreEqual(2, m.Focus, "repeats every 0.22 s");
            m.Step(None, Dt);
            m.Step(Right, Dt);                              // select Extreme → layer column
            Assert.AreEqual(SelectorColumn.Layer, m.Column);
            for (int i = 0; i < 30; i++) m.Step(Right, Dt); // only once while held (not confirmed)
            Assert.IsTrue(m.IsOpen);
        }

        [Test]
        public void HatHeldWhileOpening_IsIgnoredUntilReleased()
        {
            var m = new FbwSelectorLogic();
            m.Open(FlightMode.Normal, AssistLayer.L3_ActiveAI);
            m.Step(Right, Dt);
            m.Step(Right, Dt);
            Assert.AreEqual(SelectorColumn.Mode, m.Column, "▶ held when opening is ignored");
            m.Step(None, Dt);
            Tap(m, Right);
            Assert.AreEqual(SelectorColumn.Layer, m.Column);
        }

        [UnityTest]
        public IEnumerator Apply_ChangesFbwModeAndLayer_AndStatusShowsIt()
        {
            var go = new GameObject("TestShip");
            go.AddComponent<Rigidbody>();
            go.AddComponent<FlyByWire>();
            go.AddComponent<ShipFlight>();
            var modes = go.AddComponent<FbwModeController>();
            var menu = go.AddComponent<CockpitFbwSelector>();
            yield return null;   // Start (UI creation)

            menu.Logic.Open(modes.Mode, modes.BaseLayer);
            menu.Logic.Step(Vector2.zero, Dt);
            menu.Logic.Move(-1);                            // Normal → Cruise
            menu.Logic.Right();
            menu.Logic.Move(2);                             // L3 → L1
            menu.Apply(menu.Logic.Right());
            Assert.AreEqual(FlightMode.Cruise, modes.Mode);
            Assert.AreEqual(AssistLayer.L1_Minimal, modes.BaseLayer);
            Assert.IsTrue(modes.IsBlending, "via mode transition blending");
            StringAssert.Contains("CRUISE", CockpitFbwSelector.ActiveSummary(modes));
            StringAssert.Contains("L1 NONE", CockpitFbwSelector.ActiveSummary(modes));
            StringAssert.Contains("N/A", CockpitFbwSelector.SkimSummary(modes), "Cruise has no Ground Skim");

            // Barebone: layer remembered, display shows AI OFF
            menu.Logic.Open(modes.Mode, modes.BaseLayer);
            menu.Logic.Step(Vector2.zero, Dt);
            menu.Logic.Move(3);
            menu.Apply(menu.Logic.Right());
            Assert.AreEqual(FlightMode.Barebone, modes.Mode);
            Assert.AreEqual(AssistLayer.L1_Minimal, modes.BaseLayer, "entering Barebone still remembers the pilot's chosen layer");
            StringAssert.Contains("AI OFF", CockpitFbwSelector.ActiveSummary(modes));
            Object.Destroy(go);
        }
    }
}
