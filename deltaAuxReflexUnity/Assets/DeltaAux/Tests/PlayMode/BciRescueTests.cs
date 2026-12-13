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
    /// Last-moment rescue based on predicted closest approach (Predicted CPA) + BCI state (FOCUS / CALM / PANIC) × AI layer integration.
    /// No NIL server. The pilot is flying via CommandProvider (→ the L4 no-response arm never triggers, only the last-moment rescue is judged).
    /// AI evasion only on L3 (LLM + NIL), or on L1 · L2 when in PANIC (L1 normally = no AI).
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
            ship.AddComponent<ThreatAdvisor>();   // ThreatAdvisor attaches BciLayerLink
            ship.SetActive(true);
            hull.Damaged += (a, _) => damage += a;
            hull.Respawned += () => destroyed = true;
            Advisor.BreakExecuted += b => breaks.Add(b);
        }

        /// <summary>Unguided SAM flying straight — comes from 1500 m ahead of the ship, offset sideways by offset (predicted closest approach = offset).</summary>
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
        //  1. Last-moment rescue
        // ─────────────────────────────────────────────

        /// <summary>The pilot is pushing forward (input present → not a no-response arm) but can't get out of the missile path → predicted closest 10 m → rescue.</summary>
        [UnityTest]
        public IEnumerator Rescue_PilotInputButPredictedHit_AiEvades()
        {
            MakeShip(FlightMode.Normal, AssistLayer.L3_ActiveAI, new Vector3(0f, 1500f, 0f));
            yield return Seconds(0.5f);
            cmd = new PilotCommand { surge = 1f };
            var m = StraightMissile(10f);
            yield return UntilDone(m);
            Assert.IsTrue(breaks.Exists(b => b.armedBy == "rescue" && b.executed), "last-moment rescue evasion executed");
            var first = breaks.Find(b => b.armedBy == "rescue" && b.stage > 0);
            Assert.LessOrEqual(first.ttc, Advisor.rescueTti + 0.02f, "within 1.8 s of impact");
            Assert.IsFalse(destroyed, "rescue — survived");
        }

        /// <summary>
        /// Real SAM (command guided) — the pilot keeps pushing right and boosting but the guided missile follows →
        /// last-moment rescue + priority just before the hit, first evade direction = the right the pilot was pushing → survives.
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
                // pilot: keeps pushing right, and boosts as the missile gets close (trying to dodge on their own)
                float dist = m != null ? Vector3.Distance(m.transform.position, ship.transform.position) : 0f;
                cmd = new PilotCommand { sway = 1f, boost = dist < 2500f };
                priority |= Flight.AiPriorityActive;
                yield return new WaitForFixedUpdate();
            }
            yield return Seconds(0.3f);
            var rescue = breaks.FindAll(b => b.armedBy == "rescue" && b.executed && b.stage > 0);
            Assert.Greater(rescue.Count, 0, "last-moment rescue fires even while the pilot is flying");
            Assert.AreEqual(Vector3.right, rescue[0].dir, "first evade direction = the right the pilot was pushing");
            Assert.IsTrue(priority, "priority just before the hit (AI evasion over pilot boost · stick)");
            Assert.IsFalse(destroyed, "survived");
        }

        /// <summary>The pilot slides sideways and the predicted closest approach opens past 50 m → no AI intervention.</summary>
        [UnityTest]
        public IEnumerator PilotDodgeWide_NoAiIntervention()
        {
            MakeShip(FlightMode.Normal, AssistLayer.L3_ActiveAI, new Vector3(0f, 1500f, 0f));
            yield return Seconds(0.5f);
            cmd = new PilotCommand { sway = 1f, boost = true };   // boost sideways from the start
            var m = StraightMissile(10f, 2000f);
            yield return UntilDone(m);
            Assert.AreEqual(0, breaks.Count, "pilot evasion respected — no AI evasion");
            Assert.AreEqual(0f, damage);
            Assert.AreNotEqual("rescue", Advisor.RescueState);
        }

        // ─────────────────────────────────────────────
        //  2 · 3. BCI state × layer, hysteresis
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

        /// <summary>Predicted closest 35 m: CALM (radius 40) rescues, FOCUS (radius 30) trusts the pilot and does not intervene.</summary>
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
            if (state == BioState.Calm) Assert.IsTrue(rescued, "CALM: 35 m ≤ 40 m → rescue");
            else Assert.IsFalse(rescued, "FOCUS: 35 m > 30 m → no intervention");
        }

        /// <summary>L1 normally = no AI: no AI evasion even at predicted closest 10 m. In the same situation with PANIC, OpenDecider auto-evasion → rescue.</summary>
        [UnityTest]
        public IEnumerator L1_NoAiWhenCalm_PanicEnablesAutoEvasion([Values(false, true)] bool panic)
        {
            MakeShip(FlightMode.Normal, AssistLayer.L1_Minimal, new Vector3(0f, 1500f, 0f));
            yield return Seconds(0.5f);
            if (panic) Flight.SetBioState(BioState.Panic);
            cmd = new PilotCommand { surge = 1f };
            yield return Seconds(0.7f);   // PANIC held 0.5 s → auto-evasion on
            Assert.AreEqual(panic, Modes.PanicEvasionActive);
            Assert.AreEqual(AssistLayer.L1_Minimal, Modes.EffectiveLayer, "layer unchanged (not a temporary L3)");
            var m = StraightMissile(10f);
            yield return UntilDone(m);
            bool evaded = breaks.Exists(b => b.executed);
            if (panic)
            {
                Assert.IsTrue(evaded, "L1 + PANIC → auto-evasion");
                Assert.AreEqual("C", breaks.Find(b => b.executed).plan, "L1 = multi-stage maneuver only");
                StringAssert.Contains("+panic", breaks[0].basis);
                Assert.IsFalse(Modes.AllowsAiOverride, "evasion only — not override");
            }
            else
            {
                Assert.IsFalse(evaded, "L1 normally = no AI (pure manual)");
                Assert.AreEqual(0, breaks.Count);
            }
        }

        [UnityTest]
        public IEnumerator Bci_Panic_NoiseIgnored_SustainedEnablesEvasionOnly_HoldThenRelease([Values(AssistLayer.L1_Minimal, AssistLayer.L2_Coop)] AssistLayer layer)
        {
            MakeShip(FlightMode.Normal, layer, new Vector3(0f, 1500f, 0f));
            var modes = Modes;
            yield return Seconds(0.5f);
            Assert.IsFalse(modes.AllowsAiEvasion, "no evasion normally");

            // momentary noise (0.3 s) → ignored
            Flight.SetBioState(BioState.Panic);
            yield return Seconds(0.3f);
            Flight.SetBioState(BioState.Calm);
            yield return Seconds(0.3f);
            Assert.IsFalse(Bci.Promoted, "PANIC noise under 0.5 s is ignored");
            Assert.IsFalse(modes.PanicEvasionActive);

            // held 0.5 s or more → OpenDecider auto-evasion only
            Flight.SetBioState(BioState.Panic);
            yield return Seconds(0.7f);
            Assert.IsTrue(Bci.Promoted, "PANIC 0.5 s or more → auto-evasion");
            Assert.IsTrue(modes.PanicEvasionActive && modes.AllowsAiEvasion && modes.AllowsNil);
            Assert.AreEqual(layer, modes.EffectiveLayer, "no layer promotion");
            Assert.IsFalse(modes.IsLayerOverridden);
            Assert.IsFalse(modes.AllowsAiOverride, "override · coop assist still off");
            Assert.AreEqual(layer == AssistLayer.L2_Coop, modes.AllowsLlm, "LLM follows the layer");
            Assert.IsTrue(Bci.PanicPriority, "AI evasion has priority during PANIC");
            Assert.AreEqual(Flight.speedLimitMax + Flight.panicSpeedBonus, Flight.TopSpeed, 1e-3f, "PANIC speed + 60");

            // release → held 3 s → off
            Flight.SetBioState(BioState.Calm);
            yield return Seconds(2.5f);
            Assert.IsTrue(modes.PanicEvasionActive, "held for 3 s after PANIC ends");
            float t0 = Time.time;
            while (Bci.Promoted && Time.time - t0 < 2f) yield return new WaitForFixedUpdate();
            Assert.IsFalse(Bci.Promoted, "released after about 3 s");
            Assert.IsFalse(modes.PanicEvasionActive);
            Assert.IsFalse(modes.AllowsAiEvasion);
        }

        [UnityTest]
        public IEnumerator Bci_PanicWithMissileWarning_EnablesImmediately()
        {
            MakeShip(FlightMode.Normal, AssistLayer.L1_Minimal, new Vector3(0f, 1500f, 0f));
            yield return Seconds(0.5f);
            var m = StraightMissile(500f, 6000f);   // warning only (far away, missing path)
            yield return new WaitForFixedUpdate();
            Flight.SetBioState(BioState.Panic);
            yield return new WaitForFixedUpdate();
            yield return new WaitForFixedUpdate();
            Assert.IsTrue(Bci.Promoted, "PANIC + missile warning → without waiting 0.5 s");
            Assert.IsTrue(Modes.PanicEvasionActive);
            Assert.AreEqual(AssistLayer.L1_Minimal, Modes.EffectiveLayer);
            Object.Destroy(m.gameObject);
        }

        /// <summary>Barebone: BCI off — ongoing PANIC auto-evasion released, re-entering PANIC does nothing, thresholds are CALM.</summary>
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
            Assert.IsFalse(Modes.PanicEvasionActive, "Barebone → PANIC evasion released");
            Assert.IsFalse(Bci.Promoted);
            Assert.IsFalse(Bci.Active, "BCI off");
            Assert.AreEqual(BioState.Calm, Flight.Bio, "PANIC forcibly cleared");

            Flight.SetBioState(BioState.Panic);   // even if EEG · mockup feeds PANIC again
            yield return Seconds(1f);
            Assert.AreEqual(BioState.Calm, Flight.Bio);
            Assert.IsFalse(Bci.Promoted || Modes.PanicEvasionActive || Modes.AllowsAiEvasion, "no PANIC in Barebone");
            Assert.AreEqual(Bci.calmThreshold, Bci.EvadeThreshold, 1e-4f);
            Assert.AreEqual(Flight.speedLimitMax + Flight.panicSpeedBonus, Flight.TopSpeed, 1e-3f, "Barebone always 360 (does not stack with the PANIC bonus)");

            // no AI evasion even when a missile comes
            cmd = new PilotCommand { surge = 1f };
            var m = StraightMissile(10f);
            yield return UntilDone(m);
            Assert.AreEqual(0, breaks.Count, "Barebone = no AI evasion");
        }
    }
}
