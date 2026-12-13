using System.Collections;
using System.Collections.Generic;
using DeltaAux.AI;
using DeltaAux.Combat;
using DeltaAux.Flight;
using DeltaAux.Input;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace DeltaAux.Tests
{
    /// <summary>
    /// 예상 최근접 거리(Predicted CPA) 기반 막판 구제 + BCI 상태(FOCUS / CALM / PANIC) × AI 레이어 연동.
    /// NIL 서버 없음. 조종사는 CommandProvider로 조작 중 (→ L4 무반응 arm은 안 걸림, 막판 구제만 판단).
    /// AI 회피는 L3(LLM + NIL), 또는 L1 · L2에서 PANIC일 때만 (L1 평시 = AI 없음).
    /// </summary>
    public sealed class BciRescueTests
    {
        GameObject ship, site;
        PilotCommand cmd;
        float prevScale;
        readonly List<BreakInfo> breaks = new List<BreakInfo>();
        float damage;
        bool destroyed;

        [SetUp]
        public void SetUp()
        {
            prevScale = Time.timeScale;
            breaks.Clear();
            damage = 0f;
            destroyed = false;
            cmd = default;
        }

        [TearDown]
        public void TearDown()
        {
            Time.timeScale = prevScale;
            if (ship != null) Object.Destroy(ship);
            if (site != null) Object.Destroy(site);
            foreach (var m in Object.FindObjectsByType<MissileController>(FindObjectsSortMode.None)) Object.Destroy(m.gameObject);
            foreach (var c in Object.FindObjectsByType<Countermeasure>(FindObjectsSortMode.None)) Object.Destroy(c.gameObject);
        }

        static IEnumerator Seconds(float s)
        {
            float end = Time.time + s;
            while (Time.time < end) yield return new WaitForFixedUpdate();
        }

        FbwModeController Modes => ship.GetComponent<FbwModeController>();
        ShipFlight Flight => ship.GetComponent<ShipFlight>();
        BciLayerLink Bci => ship.GetComponent<BciLayerLink>();
        ThreatAdvisor Advisor => ship.GetComponent<ThreatAdvisor>();

        void MakeShip(FlightMode mode, AssistLayer layer, Vector3 pos)
        {
            ship = new GameObject("RescueShip");
            ship.SetActive(false);
            int pl = LayerMask.NameToLayer(CombatLayers.Player);
            if (pl >= 0) ship.layer = pl;
            ship.transform.position = pos;
            ship.AddComponent<Rigidbody>().mass = 1f;
            ship.AddComponent<BoxCollider>().size = new Vector3(2f, 0.6f, 4f);
            ship.AddComponent<FlyByWire>();
            ship.AddComponent<ShipFlight>().CommandProvider = () => cmd;
            var t = ship.AddComponent<Targetable>();
            t.kind = ContactKind.Player;
            t.faction = Faction.Player;
            var hull = ship.AddComponent<PlayerHull>();
            ship.AddComponent<CountermeasureDispenser>().pilotControls = false;
            var modes = ship.AddComponent<FbwModeController>();
            modes.SetFlightMode(mode);
            modes.SetAssistLayer(layer);
            ship.AddComponent<OverrideLayers>();
            ship.AddComponent<TacticalAssistBridge>().udpEnabled = false;
            ship.AddComponent<ThreatAdvisor>();   // BciLayerLink는 ThreatAdvisor가 붙임
            ship.SetActive(true);
            hull.Damaged += (a, _) => damage += a;
            hull.Respawned += () => destroyed = true;
            Advisor.BreakExecuted += b => breaks.Add(b);
        }

        /// <summary>유도 없이 직진하는 SAM — 기체 정면 1500 m에서 옆으로 offset만큼 비켜 날아옴 (예상 최근접 거리 = offset).</summary>
        MissileController StraightMissile(float offset, float range = 1500f)
        {
            var d = MissileData.CreateHeavySam();
            d.guidanceDelay = 1000f; d.lostTargetSelfDestruct = 0f; d.fuzeArmTime = 0f;
            d.boostTime = 0f; d.sustainTime = 0f; d.gravity = false; d.dragK = 0f; d.inducedDrag = 0f; d.minSpeed = 0f;
            d.exhaust.pointLight = false;
            Vector3 p = ship.transform.position;
            return MissileController.Launch(d, Faction.Enemy, p + new Vector3(offset, 0f, range), Quaternion.LookRotation(Vector3.back),
                                            new Vector3(0f, 0f, -(444f - d.launchSpeed)), ship.GetComponent<Targetable>());
        }

        IEnumerator UntilDone(MissileController m, float timeout = 8f)
        {
            float t0 = Time.time;
            while (m != null && !m.Done && Time.time - t0 < timeout && !destroyed) yield return new WaitForFixedUpdate();
            yield return Seconds(0.2f);
        }

        // ─────────────────────────────────────────────
        //  1. 막판 구제
        // ─────────────────────────────────────────────

        /// <summary>조종사가 앞으로 밀고 있지만(입력 있음 → 무반응 arm 아님) 미사일 경로에서 못 벗어남 → 예상 최근접 10 m → 구제.</summary>
        [UnityTest]
        public IEnumerator Rescue_PilotInputButPredictedHit_AiEvades()
        {
            MakeShip(FlightMode.Normal, AssistLayer.L3_ActiveAI, new Vector3(0f, 1500f, 0f));
            yield return Seconds(0.5f);
            cmd = new PilotCommand { surge = 1f };
            var m = StraightMissile(10f);
            yield return UntilDone(m);
            Assert.IsTrue(breaks.Exists(b => b.armedBy == "rescue" && b.executed), "막판 구제 회피 실행");
            var first = breaks.Find(b => b.armedBy == "rescue" && b.stage > 0);
            Assert.LessOrEqual(first.ttc, Advisor.rescueTti + 0.02f, "충돌 1.8 s 안에서");
            Assert.IsFalse(destroyed, "구제 — 생존");
        }

        /// <summary>
        /// 실제 SAM(지령 유도) — 조종사가 계속 오른쪽으로 밀고 부스트를 눌렀지만 유도 미사일이 따라옴 →
        /// 막판 구제 + 피격 직전 우선권, 첫 회피 방향은 조종사가 밀던 오른쪽 → 생존.
        /// </summary>
        [UnityTest]
        public IEnumerator Rescue_PilotStickAndBoost_GuidedSam_Survives()
        {
            Time.timeScale = 8f;
            MakeShip(FlightMode.Normal, AssistLayer.L3_ActiveAI, new Vector3(0f, 1500f, 8000f));
            site = new GameObject("SamSite");
            site.SetActive(false);
            var s = site.AddComponent<SamSite>();
            s.ciws = false;
            s.launchInterval = 1000f;
            site.SetActive(true);
            Physics.SyncTransforms();
            yield return Seconds(0.6f);
            var m = s.ForceLaunch();
            Assert.IsNotNull(m);
            bool priority = false;
            float t0 = Time.time;
            while (m != null && !m.Done && Time.time - t0 < 40f && !destroyed)
            {
                // 조종사: 오른쪽으로 계속 밀고, 미사일이 가까워지면 부스트도 (스스로 피하려 함)
                float dist = m != null ? Vector3.Distance(m.transform.position, ship.transform.position) : 0f;
                cmd = new PilotCommand { sway = 1f, boost = dist < 2500f };
                priority |= Flight.AiPriorityActive;
                yield return new WaitForFixedUpdate();
            }
            yield return Seconds(0.3f);
            var rescue = breaks.FindAll(b => b.armedBy == "rescue" && b.executed && b.stage > 0);
            Assert.Greater(rescue.Count, 0, "조종사 조작 중에도 막판 구제 발동");
            Assert.AreEqual(Vector3.right, rescue[0].dir, "첫 회피 방향 = 조종사가 밀던 오른쪽");
            Assert.IsTrue(priority, "피격 직전 우선권 (조종사 부스트 · 스틱보다 AI 회피 우선)");
            Assert.IsFalse(destroyed, "생존");
        }

        /// <summary>조종사가 옆으로 빠져 예상 최근접 거리가 50 m 넘게 벌어짐 → AI 개입 없음.</summary>
        [UnityTest]
        public IEnumerator PilotDodgeWide_NoAiIntervention()
        {
            MakeShip(FlightMode.Normal, AssistLayer.L3_ActiveAI, new Vector3(0f, 1500f, 0f));
            yield return Seconds(0.5f);
            cmd = new PilotCommand { sway = 1f, boost = true };   // 처음부터 옆으로 부스트
            var m = StraightMissile(10f, 2000f);
            yield return UntilDone(m);
            Assert.AreEqual(0, breaks.Count, "조종사 회피 존중 — AI 회피 없음");
            Assert.AreEqual(0f, damage);
            Assert.AreNotEqual("rescue", Advisor.RescueState);
        }

        // ─────────────────────────────────────────────
        //  2 · 3. BCI 상태 × 레이어, 히스테리시스
        // ─────────────────────────────────────────────

        [UnityTest]
        public IEnumerator Bci_Thresholds_FocusCalmPanic()
        {
            MakeShip(FlightMode.Normal, AssistLayer.L2_Coop, new Vector3(0f, 1500f, 0f));
            yield return null;
            Flight.SetBioState(BioState.Focus);
            Assert.AreEqual(0.70f, Bci.EvadeThreshold, 1e-4f);
            Assert.AreEqual(30f, Advisor.RescueRadius, 1e-4f);
            Flight.SetBioState(BioState.Calm);
            Assert.AreEqual(0.55f, Bci.EvadeThreshold, 1e-4f);
            Assert.AreEqual(40f, Advisor.RescueRadius, 1e-4f);
            Flight.SetBioState(BioState.Panic);
            Assert.AreEqual(0.35f, Bci.EvadeThreshold, 1e-4f);
        }

        /// <summary>예상 최근접 35 m: CALM(반경 40)은 구제, FOCUS(반경 30)는 조종사를 믿고 개입 안 함.</summary>
        [UnityTest]
        public IEnumerator Bci_FocusTightensRescueRadius([Values(BioState.Calm, BioState.Focus)] BioState state)
        {
            MakeShip(FlightMode.Normal, AssistLayer.L3_ActiveAI, new Vector3(0f, 1500f, 0f));
            yield return Seconds(0.5f);
            Flight.SetBioState(state);
            cmd = new PilotCommand { surge = 1f };
            var m = StraightMissile(35f);
            yield return UntilDone(m);
            bool rescued = breaks.Exists(b => b.armedBy == "rescue");
            if (state == BioState.Calm) Assert.IsTrue(rescued, "CALM: 35 m ≤ 40 m → 구제");
            else Assert.IsFalse(rescued, "FOCUS: 35 m > 30 m → 개입 안 함");
        }

        /// <summary>L1 평시 = AI 없음: 예상 최근접 10 m여도 AI 회피 안 함. 같은 상황에서 PANIC이면 OpenDecider 자동 회피 → 구제.</summary>
        [UnityTest]
        public IEnumerator L1_NoAiWhenCalm_PanicEnablesAutoEvasion([Values(false, true)] bool panic)
        {
            MakeShip(FlightMode.Normal, AssistLayer.L1_Minimal, new Vector3(0f, 1500f, 0f));
            yield return Seconds(0.5f);
            if (panic) Flight.SetBioState(BioState.Panic);
            cmd = new PilotCommand { surge = 1f };
            yield return Seconds(0.7f);   // PANIC 0.5 s 지속 → 자동 회피 켜짐
            Assert.AreEqual(panic, Modes.PanicEvasionActive);
            Assert.AreEqual(AssistLayer.L1_Minimal, Modes.EffectiveLayer, "레이어는 그대로 (임시 L3 아님)");
            var m = StraightMissile(10f);
            yield return UntilDone(m);
            bool evaded = breaks.Exists(b => b.executed);
            if (panic)
            {
                Assert.IsTrue(evaded, "L1 + PANIC → 자동 회피");
                Assert.AreEqual("C", breaks.Find(b => b.executed).plan, "L1 = 다단 기동만");
                StringAssert.Contains("+panic", breaks[0].basis);
                Assert.IsFalse(Modes.AllowsAiOverride, "회피만 — 오버라이드는 아님");
            }
            else
            {
                Assert.IsFalse(evaded, "L1 평시 = AI 없음 (순수 수동)");
                Assert.AreEqual(0, breaks.Count);
            }
        }

        [UnityTest]
        public IEnumerator Bci_Panic_NoiseIgnored_SustainedEnablesEvasionOnly_HoldThenRelease([Values(AssistLayer.L1_Minimal, AssistLayer.L2_Coop)] AssistLayer layer)
        {
            MakeShip(FlightMode.Normal, layer, new Vector3(0f, 1500f, 0f));
            var modes = Modes;
            yield return Seconds(0.5f);
            Assert.IsFalse(modes.AllowsAiEvasion, "평시 회피 없음");

            // 순간 노이즈 (0.3 s) → 무시
            Flight.SetBioState(BioState.Panic);
            yield return Seconds(0.3f);
            Flight.SetBioState(BioState.Calm);
            yield return Seconds(0.3f);
            Assert.IsFalse(Bci.Promoted, "0.5 s 미만 PANIC 노이즈는 무시");
            Assert.IsFalse(modes.PanicEvasionActive);

            // 0.5 s 이상 지속 → OpenDecider 자동 회피만
            Flight.SetBioState(BioState.Panic);
            yield return Seconds(0.7f);
            Assert.IsTrue(Bci.Promoted, "0.5 s 이상 PANIC → 자동 회피");
            Assert.IsTrue(modes.PanicEvasionActive && modes.AllowsAiEvasion && modes.AllowsNil);
            Assert.AreEqual(layer, modes.EffectiveLayer, "레이어 승격 없음");
            Assert.IsFalse(modes.IsLayerOverridden);
            Assert.IsFalse(modes.AllowsAiOverride, "오버라이드 · 협조 보조는 여전히 꺼짐");
            Assert.AreEqual(layer == AssistLayer.L2_Coop, modes.AllowsLlm, "LLM은 레이어대로");
            Assert.IsTrue(Bci.PanicPriority, "PANIC 동안 AI 회피 우선");
            Assert.AreEqual(Flight.speedLimitMax + Flight.panicSpeedBonus, Flight.TopSpeed, 1e-3f, "PANIC 가속 + 60");

            // 해제 → 3 s 유지 → 꺼짐
            Flight.SetBioState(BioState.Calm);
            yield return Seconds(2.5f);
            Assert.IsTrue(modes.PanicEvasionActive, "PANIC 해제 뒤 3 s 동안 유지");
            float t0 = Time.time;
            while (Bci.Promoted && Time.time - t0 < 2f) yield return new WaitForFixedUpdate();
            Assert.IsFalse(Bci.Promoted, "약 3 s 뒤 해제");
            Assert.IsFalse(modes.PanicEvasionActive);
            Assert.IsFalse(modes.AllowsAiEvasion);
        }

        [UnityTest]
        public IEnumerator Bci_PanicWithMissileWarning_EnablesImmediately()
        {
            MakeShip(FlightMode.Normal, AssistLayer.L1_Minimal, new Vector3(0f, 1500f, 0f));
            yield return Seconds(0.5f);
            var m = StraightMissile(500f, 6000f);   // 경보만 (멀리, 빗나가는 경로)
            yield return new WaitForFixedUpdate();
            Flight.SetBioState(BioState.Panic);
            yield return new WaitForFixedUpdate();
            yield return new WaitForFixedUpdate();
            Assert.IsTrue(Bci.Promoted, "PANIC + 미사일 경보 → 0.5 s 기다리지 않고");
            Assert.IsTrue(Modes.PanicEvasionActive);
            Assert.AreEqual(AssistLayer.L1_Minimal, Modes.EffectiveLayer);
            Object.Destroy(m.gameObject);
        }

        /// <summary>Barebone: BCI 꺼짐 — 진행 중인 PANIC 자동 회피 해제, PANIC을 다시 넣어도 아무 일 없음, 임계값은 CALM.</summary>
        [UnityTest]
        public IEnumerator Barebone_DisablesBci_ClearsPanicEvasion()
        {
            MakeShip(FlightMode.Normal, AssistLayer.L2_Coop, new Vector3(0f, 1500f, 0f));
            yield return Seconds(0.5f);
            Flight.SetBioState(BioState.Panic);
            yield return Seconds(0.7f);
            Assert.IsTrue(Modes.PanicEvasionActive);

            Modes.SetFlightMode(FlightMode.Barebone);
            yield return new WaitForFixedUpdate();
            yield return new WaitForFixedUpdate();
            Assert.IsFalse(Modes.PanicEvasionActive, "Barebone → PANIC 회피 해제");
            Assert.IsFalse(Bci.Promoted);
            Assert.IsFalse(Bci.Active, "BCI 꺼짐");
            Assert.AreEqual(BioState.Calm, Flight.Bio, "PANIC 강제 해제");

            Flight.SetBioState(BioState.Panic);   // EEG · 목업이 다시 PANIC을 넣어도
            yield return Seconds(1f);
            Assert.AreEqual(BioState.Calm, Flight.Bio);
            Assert.IsFalse(Bci.Promoted || Modes.PanicEvasionActive || Modes.AllowsAiEvasion, "Barebone엔 PANIC 없음");
            Assert.AreEqual(Bci.calmThreshold, Bci.EvadeThreshold, 1e-4f);
            Assert.AreEqual(Flight.speedLimitMax + Flight.panicSpeedBonus, Flight.TopSpeed, 1e-3f, "Barebone 상시 360 (PANIC 보너스와 겹치지 않음)");

            // 미사일이 와도 AI 회피 없음
            cmd = new PilotCommand { surge = 1f };
            var m = StraightMissile(10f);
            yield return UntilDone(m);
            Assert.AreEqual(0, breaks.Count, "Barebone = AI 회피 없음");
        }
    }
}
