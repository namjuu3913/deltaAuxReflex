using System.Collections;
using System.Text;
using DeltaAux.AI;
using DeltaAux.Combat;
using DeltaAux.Flight;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace DeltaAux.Tests
{
    /// <summary>
    /// A real large SAM (SamSite radar + command guidance + 30 m proximity fuze — detonates at closest approach) vs. player AI evasion (ThreatAdvisor → FBW).
    /// Armed via L4 (pilot unresponsive) without a NIL server. L1 · L2 sweeps are in the PANIC auto-evade state (no AI evasion normally).
    /// Measurement note: when the hull reaches 0, PlayerHull respawns at the spawn point and resets the hull to 100 → damage is counted via Damaged, destruction via Respawned.
    /// </summary>
    public sealed class SamEvasionTests
    {
        GameObject ship, site, ridge;
        float prevScale;

        [SetUp]
        public void SetUp()
        {
            prevScale = Time.timeScale;
            Time.timeScale = 8f;   // only speeds up simulation time (physics tick stays 1/60 s)
        }

        [TearDown]
        public void TearDown()
        {
            Time.timeScale = prevScale;
            if (ship != null) Object.Destroy(ship);
            if (site != null) Object.Destroy(site);
            if (ridge != null) Object.Destroy(ridge);
            foreach (var m in Object.FindObjectsByType<MissileController>(FindObjectsSortMode.None)) Object.Destroy(m.gameObject);
            foreach (var c in Object.FindObjectsByType<Countermeasure>(FindObjectsSortMode.None)) Object.Destroy(c.gameObject);
        }

        public enum Heading { Away, Beam, HeadOn, Hover }
        public enum Setup { L1, L2, L3, Legacy }

        static IEnumerator Seconds(float s)
        {
            float end = Time.time + s;
            while (Time.time < end) yield return new WaitForFixedUpdate();
        }

        static Vector3 Dir(Heading h) => h switch
        {
            Heading.Away => Vector3.forward, Heading.Beam => Vector3.right, Heading.HeadOn => Vector3.back, _ => Vector3.zero,
        };

        GameObject Ship(FlightMode mode, AssistLayer layer, bool evade, EvasionStyle style, Vector3 pos, Vector3 dir, float speed)
        {
            var go = new GameObject("SamEvalShip");
            go.SetActive(false);
            int pl = LayerMask.NameToLayer(CombatLayers.Player);
            if (pl >= 0) go.layer = pl;
            go.transform.SetPositionAndRotation(pos, Quaternion.LookRotation(dir == Vector3.zero ? Vector3.forward : dir));
            go.AddComponent<Rigidbody>().mass = 1f;
            go.AddComponent<BoxCollider>().size = new Vector3(2f, 0.6f, 4f);
            go.AddComponent<FlyByWire>();
            var flight = go.AddComponent<ShipFlight>();
            flight.CommandProvider = () => default;   // pilot unresponsive → L4 arms
            var t = go.AddComponent<Targetable>();
            t.kind = ContactKind.Player;
            t.faction = Faction.Player;
            go.AddComponent<PlayerHull>();
            go.AddComponent<CountermeasureDispenser>().pilotControls = false;
            var modes = go.AddComponent<FbwModeController>();
            modes.debugCruiseThrottle = Mathf.Clamp01(speed / flight.speedLimitMax);
            modes.SetFlightMode(mode);
            modes.SetAssistLayer(layer);
            if (evade)
            {
                go.AddComponent<OverrideLayers>();
                go.AddComponent<TacticalAssistBridge>().udpEnabled = false;
                go.AddComponent<ThreatAdvisor>().style = style;
            }
            go.SetActive(true);
            go.GetComponent<Rigidbody>().linearVelocity = dir * speed;
            return go;
        }

        SamSite Site()
        {
            site = new GameObject("SamSite");
            site.SetActive(false);
            var s = site.AddComponent<SamSite>();
            s.ciws = false;
            s.launchInterval = 1000f;   // a single shot for this test
            site.SetActive(true);
            Physics.SyncTransforms();
            return s;
        }

        /// <summary>Result of one engagement.</summary>
        sealed class Outcome
        {
            public float damage, cpa = float.PositiveInfinity, detDist = -1f, maxTimingErr;
            public bool destroyed, detonated, lost, seduced;
            public int chaff;
            public string plan = "-", stages = "", trace = "";
        }

        IEnumerator Engage(SamSite s, Outcome o)
        {
            var hull = ship.GetComponent<PlayerHull>();
            var advisor = ship.GetComponent<ThreatAdvisor>();
            var disp = ship.GetComponent<CountermeasureDispenser>();
            int chaff0 = disp.chaff;
            yield return Seconds(0.6f);   // mode blending + radar tracking
            var m = s.ForceLaunch();
            Assert.IsNotNull(m, "SAM launched");
            var stages = new StringBuilder();
            if (advisor != null)
                advisor.BreakExecuted += b =>
                {
                    o.plan = b.plan;
                    stages.Append($" {b.stage}:{b.ttc:0.00}/{b.plannedTtc:0.00}{(b.executed ? "" : "x")}");
                    if (b.executed && b.stage > 0 && b.ttc <= b.plannedTtc) o.maxTimingErr = Mathf.Max(o.maxTimingErr, b.plannedTtc - b.ttc);
                };
            hull.Damaged += (amt, src) =>
            {
                o.damage += amt;
                if (m != null) o.detDist = Vector3.Distance(m.transform.position, ship.transform.position);   // before respawn
            };
            hull.Respawned += () => o.destroyed = true;
            m.Detonated += (_, __) => o.detonated = true;
            m.TargetLost += _ => o.lost = true;
            s.Radar.Seduced += _ => o.seduced = true;

            float t0 = Time.time, lastTrace = -1f;
            var trace = new StringBuilder();
            while (m != null && !m.Done && Time.time - t0 < 40f && !o.destroyed)
            {
                yield return new WaitForFixedUpdate();
                if (m == null || m.Done) break;
                float d = Vector3.Distance(m.transform.position, ship.transform.position);
                o.cpa = Mathf.Min(o.cpa, d);
                if (advisor != null && d < 3000f && Time.time - lastTrace >= 0.25f)
                {
                    lastTrace = Time.time;
                    trace.Append($" [{d:0}m tgo={advisor.ActiveTgo:0.00} {advisor.DebugState}]");
                }
            }
            o.trace = trace.ToString();
            yield return Seconds(0.3f);
            o.chaff = chaff0 - disp.chaff;
            o.stages = stages.ToString();
        }

        /// <summary>
        /// For diagnostics (manual run): layer (L1 · L2 · L3 · old method) × heading × launch distance → "[SAMEVAL] …" logs.
        /// No assertions — collect the logs to build the result table.
        /// </summary>
        [UnityTest, Explicit("diagnostic sweep — pick and run it directly in the Test Runner")]
        public IEnumerator Sweep_HeavySam(
            [Values(Setup.L1, Setup.L2, Setup.L3, Setup.Legacy)] Setup setup,
            [Values(Heading.Away, Heading.Beam, Heading.HeadOn, Heading.Hover)] Heading heading,
            [Values(6000f, 8000f, 10000f, 12000f)] float range)
        {
            yield return new WaitForFixedUpdate();
            var mode = heading == Heading.Hover ? FlightMode.Normal : FlightMode.Cruise;
            var layer = setup == Setup.L1 ? AssistLayer.L1_Minimal : setup == Setup.L3 ? AssistLayer.L3_ActiveAI : AssistLayer.L2_Coop;
            var style = setup == Setup.Legacy ? EvasionStyle.SingleBreak : EvasionStyle.Layered;
            float speed = heading == Heading.Hover ? 0f : 200f;
            ship = Ship(mode, layer, true, style, new Vector3(0f, 1500f, range), Dir(heading), speed);
            // L1 · L2 have no AI evasion normally — compared in the PANIC auto-evade state (L3 is on by default)
            if (layer != AssistLayer.L3_ActiveAI) ship.GetComponent<FbwModeController>().SetPanicEvasion(1000f);
            var s = Site();
            var o = new Outcome();
            yield return Engage(s, o);
            Debug.Log($"[SAMEVAL] setup={setup} heading={heading} range={range:0} plan={o.plan} survived={!o.destroyed} " +
                      $"undamaged={o.damage <= 0f} damage={o.damage:0} cpa={o.cpa:0.0} detDist={o.detDist:0.0} lost={o.lost} " +
                      $"seduced={o.seduced} chaff={o.chaff} timingErr={o.maxTimingErr:0.000} stages:{o.stages} trace:{o.trace}");
            Assert.Pass();
        }

        /// <summary>Proximity fuze: an unguided SAM flying straight past the target (offset m, within 30 m) detonates at closest approach (target stationary · flying the same direction).</summary>
        [UnityTest]
        public IEnumerator Fuze_StraightPass([Values(0f, 200f)] float shipSpeed, [Values(2f, 10f, 25f)] float offset)
        {
            yield return new WaitForFixedUpdate();
            ship = new GameObject("FuzeShip");
            ship.SetActive(false);
            int pl = LayerMask.NameToLayer(CombatLayers.Player);
            if (pl >= 0) ship.layer = pl;
            ship.transform.position = new Vector3(0f, 1500f, 0f);
            var rb = ship.AddComponent<Rigidbody>();
            rb.useGravity = false;
            ship.AddComponent<BoxCollider>().size = new Vector3(2f, 0.6f, 4f);
            var t = ship.AddComponent<Targetable>();
            t.kind = ContactKind.Player;
            t.faction = Faction.Player;
            var hull = ship.AddComponent<PlayerHull>();
            ship.SetActive(true);
            rb.linearVelocity = new Vector3(0f, 0f, shipSpeed);
            float damage = 0f;
            hull.Damaged += (a, _) => damage += a;

            var d = MissileData.CreateHeavySam();
            d.guidanceDelay = 1000f; d.lostTargetSelfDestruct = 0f; d.fuzeArmTime = 0f;
            d.boostTime = 0f; d.sustainTime = 0f; d.gravity = false; d.dragK = 0f; d.inducedDrag = 0f; d.minSpeed = 0f;
            d.exhaust.pointLight = false;
            var m = MissileController.Launch(d, Faction.Enemy, new Vector3(offset, 1500f, -400f), Quaternion.identity,
                                             new Vector3(0f, 0f, 444f - d.launchSpeed), null);
            float cpa = float.PositiveInfinity;
            float t0 = Time.time;
            while (m != null && !m.Done && Time.time - t0 < 6f)
            {
                yield return new WaitForFixedUpdate();
                if (m == null) break;
                cpa = Mathf.Min(cpa, Vector3.Distance(m.transform.position, ship.transform.position));
            }
            yield return new WaitForFixedUpdate();
            Assert.IsTrue(m == null || m.Done, "proximity fuze detonation");
            Assert.AreEqual(offset, cpa, 1f, "at closest approach");
            Assert.Greater(damage, 0f, "within radius → damage");
        }

        /// <summary>
        /// Proximity fuze regression (guided pursuit): a real SAM chasing from behind · the side with no evasion must detonate at closest approach (within 30 m) and do damage.
        /// The old "1.6 m dud" was the measurement missing destruction → respawn (hull restored to 100, spawn point moved).
        /// </summary>
        [UnityTest]
        public IEnumerator Fuze_GuidedTailChase_DetonatesAtCpa([Values(Heading.Away, Heading.Beam)] Heading heading)
        {
            yield return new WaitForFixedUpdate();
            ship = Ship(FlightMode.Cruise, AssistLayer.L1_Minimal, false, EvasionStyle.Layered, new Vector3(0f, 1500f, 8000f), Dir(heading), 200f);
            var s = Site();
            var o = new Outcome();
            yield return Engage(s, o);
            Debug.Log($"[FUZE-GUIDED] heading={heading} detonated={o.detonated} damage={o.damage:0} destroyed={o.destroyed} cpa={o.cpa:0.0} detDist={o.detDist:0.0}");
            Assert.IsTrue(o.detonated, "detonated");
            Assert.Greater(o.damage, 0f, "damage (counted via Damaged even if the respawn restores the hull)");
            Assert.That(o.detDist, Is.InRange(0f, 31f), "within the proximity fuze radius (closest approach)");
        }

        /// <summary>
        /// L3 A (terrain masking): a ridge between the site and the ship — masked after a small descent → the AI picks A+B to dive · beam,
        /// the site radar loses track → command guidance broken → no damage.
        /// </summary>
        [UnityTest]
        public IEnumerator L3_TerrainMasking_BreaksCommandGuidance()
        {
            yield return new WaitForFixedUpdate();
            int world = LayerMask.NameToLayer(CombatLayers.World);
            if (world < 0) Assert.Ignore("No World layer");
            // site (origin) → ship (y 1500, z 8000) line of sight is at y 937 at z 5000 — ridge top 900: visible now, masked after descending just 100 m
            ridge = GameObject.CreatePrimitive(PrimitiveType.Cube);
            ridge.layer = world;
            ridge.transform.position = new Vector3(0f, 450f, 5000f);
            ridge.transform.localScale = new Vector3(14000f, 900f, 200f);
            Physics.SyncTransforms();
            ship = Ship(FlightMode.Cruise, AssistLayer.L3_ActiveAI, true, EvasionStyle.Layered, new Vector3(0f, 1500f, 8000f), Vector3.right, 200f);
            var s = Site();
            var o = new Outcome();
            yield return Engage(s, o);
            Debug.Log($"[SAM-A] plan={o.plan} lost={o.lost} damage={o.damage:0} cpa={o.cpa:0.0} chaff={o.chaff} stages:{o.stages}");
            StringAssert.StartsWith("A(terrain)", o.plan, "L3 picks terrain masking");
            Assert.IsTrue(o.lost, "site radar masked, command guidance lost");
            Assert.AreEqual(0f, o.damage, "no damage");
        }
    }
}
