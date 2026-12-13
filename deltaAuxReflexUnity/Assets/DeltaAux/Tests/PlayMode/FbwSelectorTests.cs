using System.Collections;
using DeltaAux.Flight;
using DeltaAux.Hud;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace DeltaAux.Tests
{
    /// <summary>수직 FBW 선택 메뉴 상태 기계 (FbwSelectorLogic) + FbwModeController 적용 + 상태 표시.</summary>
    public sealed class FbwSelectorTests
    {
        static readonly Vector2 Up = Vector2.up, Down = Vector2.down, Left = Vector2.left, Right = Vector2.right, None = Vector2.zero;
        const float Dt = 0.01f;

        /// <summary>햇을 한 번 눌렀다 뗌 (누름 1프레임 + 뗌 1프레임).</summary>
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
            m.Step(None, Dt);   // 열 때 눌려 있던 방향 무시 해제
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
            Assert.AreEqual(1, m.Focus, "지금 모드(Normal)에 포커스");

            Tap(m, Down);                                   // Normal → Extreme (아래 = 더 위험)
            Assert.AreEqual(FlightMode.Extreme, FbwSelectorLogic.Modes[m.Focus]);
            var r = Tap(m, Right);                          // Extreme 선택 → 레이어 열
            Assert.IsFalse(r.Applies);
            Assert.AreEqual(SelectorColumn.Layer, m.Column);
            Assert.AreEqual(FlightMode.Extreme, m.PendingMode);
            Assert.AreEqual(1, m.Focus, "지금 레이어(L2)에 포커스 — 레이어 열 가운데 행");

            Tap(m, Down);                                   // L2 → L1 (아래)
            r = Tap(m, Right);                              // 확정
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
            Assert.AreEqual(0, m.Focus, "맨 위(Cruise)에서 ▲ → 그대로 (순환 없음)");
            for (int i = 0; i < 6; i++) Tap(m, Down);
            Assert.AreEqual(FlightMode.Barebone, FbwSelectorLogic.Modes[m.Focus], "맨 아래(Barebone)에서 멈춤");
        }

        [Test]
        public void Barebone_HasNoLayer_AppliesImmediately_KeepsLayer()
        {
            var m = Opened(FlightMode.Normal, AssistLayer.L3_ActiveAI);
            Tap(m, Down);
            Tap(m, Down);
            Assert.AreEqual(FlightMode.Barebone, m.PreviewMode);
            Assert.IsFalse(FbwSelectorLogic.HasLayers(m.PreviewMode), "레이어 열 미리보기 = AI OFF");
            var r = Tap(m, Right);
            Assert.AreEqual(FlightMode.Barebone, r.mode);
            Assert.IsFalse(r.layer.HasValue, "Barebone은 레이어를 바꾸지 않음 (기억된 레이어 유지)");
            Assert.IsTrue(r.closed);
        }

        [Test]
        public void Back_FromLayerReturnsToMode_BackFromModeCancels()
        {
            var m = Opened(FlightMode.Cruise, AssistLayer.L1_Minimal);
            Tap(m, Right);
            Assert.AreEqual(SelectorColumn.Layer, m.Column);
            Assert.AreEqual(2, m.Focus, "L1 = 맨 아래 행");
            var r = Tap(m, Left);
            Assert.IsFalse(r.Applies);
            Assert.AreEqual(SelectorColumn.Mode, m.Column);
            Assert.AreEqual(FlightMode.Cruise, FbwSelectorLogic.Modes[m.Focus], "고른 모드에 포커스로 복귀");
            r = Tap(m, Left);
            Assert.IsTrue(r.closed);
            Assert.IsFalse(r.Applies, "취소 — 아무것도 적용 안 함");
            Assert.IsFalse(m.IsOpen);
        }

        [Test]
        public void UpDown_EdgeThenRepeatEvery022s_LeftRight_EdgeOnly()
        {
            var m = Opened(FlightMode.Cruise, AssistLayer.L1_Minimal);
            m.Step(Down, Dt);                               // 누르는 순간 1칸
            Assert.AreEqual(1, m.Focus);
            for (float t = 0f; t < 0.21f; t += Dt) m.Step(Down, Dt);
            Assert.AreEqual(1, m.Focus, "0.22 s 전엔 반복 없음");
            for (float t = 0f; t < 0.03f; t += Dt) m.Step(Down, Dt);
            Assert.AreEqual(2, m.Focus, "0.22 s마다 반복");
            m.Step(None, Dt);
            m.Step(Right, Dt);                              // Extreme 선택 → 레이어 열
            Assert.AreEqual(SelectorColumn.Layer, m.Column);
            for (int i = 0; i < 30; i++) m.Step(Right, Dt); // 누르고 있어도 한 번만 (확정되지 않음)
            Assert.IsTrue(m.IsOpen);
        }

        [Test]
        public void HatHeldWhileOpening_IsIgnoredUntilReleased()
        {
            var m = new FbwSelectorLogic();
            m.Open(FlightMode.Normal, AssistLayer.L3_ActiveAI);
            m.Step(Right, Dt);
            m.Step(Right, Dt);
            Assert.AreEqual(SelectorColumn.Mode, m.Column, "열 때 눌려 있던 ▶는 무시");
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
            yield return null;   // Start (UI 생성)

            menu.Logic.Open(modes.Mode, modes.BaseLayer);
            menu.Logic.Step(Vector2.zero, Dt);
            menu.Logic.Move(-1);                            // Normal → Cruise
            menu.Logic.Right();
            menu.Logic.Move(2);                             // L3 → L1
            menu.Apply(menu.Logic.Right());
            Assert.AreEqual(FlightMode.Cruise, modes.Mode);
            Assert.AreEqual(AssistLayer.L1_Minimal, modes.BaseLayer);
            Assert.IsTrue(modes.IsBlending, "모드 전환 보간으로");
            StringAssert.Contains("CRUISE", CockpitFbwSelector.ActiveSummary(modes));
            StringAssert.Contains("L1 NONE", CockpitFbwSelector.ActiveSummary(modes));
            StringAssert.Contains("N/A", CockpitFbwSelector.SkimSummary(modes), "Cruise는 Ground Skim 없음");

            // Barebone: 레이어는 기억, 표시는 AI OFF
            menu.Logic.Open(modes.Mode, modes.BaseLayer);
            menu.Logic.Step(Vector2.zero, Dt);
            menu.Logic.Move(3);
            menu.Apply(menu.Logic.Right());
            Assert.AreEqual(FlightMode.Barebone, modes.Mode);
            Assert.AreEqual(AssistLayer.L1_Minimal, modes.BaseLayer, "Barebone 진입해도 조종사가 고른 레이어는 기억");
            StringAssert.Contains("AI OFF", CockpitFbwSelector.ActiveSummary(modes));
            Object.Destroy(go);
        }
    }
}
