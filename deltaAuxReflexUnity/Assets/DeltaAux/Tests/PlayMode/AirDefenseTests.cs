using System.Collections;
using System.Collections.Generic;
using System.Linq;
using DeltaAux.AI;
using DeltaAux.Combat;
using DeltaAux.Flight;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace DeltaAux.Tests
{
    /// <summary>
    /// Ground air defense (SPAAG · MANPADS) × threat manager (RWR · IRST) × AI evasion.
    ///   SPAAG: radar mode first-order lead · bursts · RWR "AAA" / notch · clutter → optical switch (radar silent, no RWR warning, AAA_Optical only after seeing near-miss rounds)
    ///   MANPADS: no warning before launch · 1.5 s infrared lock → launch, IRST "IR" while the motor burns / flare probability (tail · max thrust ↓, side · low thrust ↑)
    ///   AI: MANPADS IRST detection → immediate flares + hard-turn plan, AAA line of fire → lateral jink, nothing when the layer blocks it
    /// </summary>
    public sealed class AirDefenseTests
    {
        sealed class Dummy : MonoBehaviour, IDamageable
        {
            public int hits;
            public Faction Faction => Faction.Player;
            public bool IsAlive => true;
            public void TakeDamage(float amount, string source) => hits++;
        }

        readonly List<GameObject> made = new List<GameObject>();
        float prevScale;

        [SetUp]
        public void SetUp()
        {
            prevScale = Time.timeScale;
            Time.timeScale = 4f;   // speeds up simulation time only (physics tick unchanged)
        }

        [TearDown]
        public void TearDown()
        {
            Time.timeScale = prevScale;
            foreach (var g in made) if (g != null) Object.Destroy(g);
            made.Clear();
            foreach (var m in Object.FindObjectsByType<MissileBase>(FindObjectsSortMode.None)) Object.Destroy(m.gameObject);
            foreach (var c in Object.FindObjectsByType<Countermeasure>(FindObjectsSortMode.None)) Object.Destroy(c.gameObject);
            foreach (var f in Object.FindObjectsByType<MissileExhaustFx>(FindObjectsSortMode.None)) Object.Destroy(f.gameObject);
        }

        GameObject Track(GameObject g) { made.Add(g); return g; }

        static IEnumerator Fixed(int n)
        {
            for (int i = 0; i < n; i++) yield return new WaitForFixedUpdate();
        }

        /// <summary>Target ship (Default layer · sphere collider · constant velocity). threats = attaches ThreatManager (+ SignatureProfile).</summary>
        Targetable Plane(Vector3 pos, Vector3 vel, bool threats = true, float radius = 2f)
        {
            var go = Track(new GameObject("Plane"));
            go.SetActive(false);
            go.transform.SetPositionAndRotation(pos, Quaternion.LookRotation(vel.sqrMagnitude > 1f ? vel : Vector3.forward));
            var rb = go.AddComponent<Rigidbody>();
            rb.useGravity = false;
            rb.linearDamping = 0f;
            rb.angularDamping = 0f;
            rb.constraints = RigidbodyConstraints.FreezeRotation;
            go.AddComponent<SphereCollider>().radius = radius;
            go.AddComponent<Dummy>();
            var t = go.AddComponent<Targetable>();
            t.kind = ContactKind.Player;
            t.faction = Faction.Player;
            if (threats)
            {
                go.AddComponent<SignatureProfile>();
                go.AddComponent<ThreatManager>();
            }
            go.SetActive(true);
            rb.linearVelocity = vel;
            return t;
        }

        SpaagSite Spaag(Vector3 pos, float damage = 0.01f, float minElev = -3f)
        {
            var go = Track(new GameObject("Spaag"));
            go.SetActive(false);
            go.transform.position = pos;
            var s = go.AddComponent<SpaagSite>();
            s.damage = damage;
            s.minElevationDeg = minElev;
            go.SetActive(true);
            s.Radar.ReseedForTest(11);
            Physics.SyncTransforms();
            return s;
        }

        ManpadsSite Manpads(Vector3 pos)
        {
            var go = Track(new GameObject("Manpads"));
            go.SetActive(false);
            go.transform.position = pos;
            var m = go.AddComponent<ManpadsSite>();
            m.missile.exhaust.pointLight = false;
            go.SetActive(true);
            Physics.SyncTransforms();
            return m;
        }

        /// <summary>Until the condition becomes true (simulation-seconds limit). true if it did.</summary>
        static IEnumerator Until(System.Func<bool> cond, float seconds, bool[] result)
        {
            float t = 0f;
            while (t < seconds)
            {
                if (cond()) { result[0] = true; yield break; }
                yield return new WaitForFixedUpdate();
                t += Time.fixedDeltaTime;
            }
            result[0] = cond();
        }

        // ─────────────────────────────────────────────
        //  SPAAG
        // ─────────────────────────────────────────────

        [UnityTest]
        public IEnumerator Spaag_RadarMode_FirstOrderLead_Bursts_RwrAaa()
        {
            var plane = Plane(new Vector3(-400f, 500f, 1200f), new Vector3(120f, 0f, -60f));
            var tm = plane.GetComponent<ThreatManager>();
            var s = Spaag(Vector3.zero);
            var ok = new bool[1];
            yield return Until(() => s.Mode == SpaagMode.Radar, 2f, ok);
            Assert.IsTrue(ok[0], $"radar lock ({s.Status})");
            Assert.AreEqual(plane, s.Target);
            Assert.IsTrue(s.RadarLocking(plane));

            // RWR: AAA radar = AAA (not a generic radar lock)
            tm.Refresh();
            Assert.AreEqual(1, tm.CountOf(ThreatCategory.AAA_Radar));
            Assert.AreEqual(0, tm.CountOf(ThreatCategory.RadarLock), "AAA radar only as AAA");
            Assert.AreEqual(ThreatDetection.Rwr, tm.Threats.First(x => x.Category == ThreatCategory.AAA_Radar).DetectedBy);
            Assert.IsTrue(tm.IsSpiked);
            Assert.IsTrue(RwrSymbols.TryAaa(s.GetComponent<Targetable>(), plane.Position, plane, out bool show, out bool locked));
            Assert.IsTrue(show && locked, "RWR AAA lock shown");

            // bursts: continuous fire at most burstTime, with cooldown in between
            float streak = 0f, longest = 0f;
            bool sawCool = false, fired = false;
            for (float t = 0f; t < 7f; t += Time.fixedDeltaTime)
            {
                yield return new WaitForFixedUpdate();
                if (s.Firing) { streak += Time.fixedDeltaTime; fired = true; } else streak = 0f;
                longest = Mathf.Max(longest, streak);
                if (fired && s.InBurstCooldown) sawCool = true;
                if (s.LastLead.valid && s.Mode == SpaagMode.Radar)
                {
                    // first-order prediction: meeting point = track position + track velocity × flight time
                    Assert.Less(Vector3.Distance(s.LastLead.interceptPoint, s.TrackPosition + s.TrackVelocity * s.LastLead.timeOfFlight), 0.05f);
                }
            }
            Assert.IsTrue(fired, $"firing ({s.Status})");
            Assert.LessOrEqual(longest, s.burstTime + 2f * Time.fixedDeltaTime, "burst time limit");
            Assert.IsTrue(sawCool, "cooldown after a burst");
            Assert.Greater(plane.GetComponent<Dummy>().hits, 0, "a constant-velocity target is hit with radar lead");

            tm.Refresh();
            var aaa = tm.Threats.FirstOrDefault(x => x.Category == ThreatCategory.AAA_Radar);
            Assert.AreEqual(EvasionManeuver.Jink, aaa.RecommendedManeuver, "AAA → lateral jink advised");
        }

        [UnityTest]
        public IEnumerator Spaag_NotchOrClutter_SwitchesToOptical_RadarSilent()
        {
            // AAA on high ground looking down (background = ground, target AGL 100 m — clutter · notch conditions)
            var plane = Plane(new Vector3(0f, 100f, 1000f), new Vector3(0f, 0f, -60f), true, 1f);
            var tm = plane.GetComponent<ThreatManager>();
            var s = Spaag(new Vector3(0f, 600f, 0f), 0.01f, -45f);
            var modes = new List<(SpaagMode from, SpaagMode to)>();
            s.ModeChanged += (a, b) => modes.Add((a, b));
            var ok = new bool[1];
            yield return Until(() => s.Mode != SpaagMode.Search, 2f, ok);
            Assert.IsTrue(ok[0], $"caught on radar while approaching (large Doppler) ({s.Status})");

            // beam maneuver (LOS speed ≈ 0) → Doppler notch / clutter → optical
            plane.GetComponent<Rigidbody>().linearVelocity = new Vector3(25f, 0f, 0f);
            yield return Until(() => s.Mode == SpaagMode.Optical, 4f, ok);
            Assert.IsTrue(ok[0], $"optical switch ({s.Status})");
            Assert.IsTrue(modes.Any(m => m.to == SpaagMode.Optical), "mode change event");
            Assert.IsFalse(s.Radar.Emitting, "optical mode: radar silent");
            Assert.IsFalse(s.RadarLocking(plane));
            Assert.AreEqual(s.opticalRange, s.CurrentRange, "optical range");
            Assert.AreEqual(s.dispersionMoa * s.opticalDispersionMultiplier, s.Guns[0].dispersionMoa, 1e-4f, "optical: dispersion ↑");

            // RWR: no AAA
            tm.Refresh();
            Assert.AreEqual(0, tm.CountOf(ThreatCategory.AAA_Radar));
            Assert.IsTrue(RwrSymbols.TryAaa(s.GetComponent<Targetable>(), plane.Position, plane, out bool show, out _));
            Assert.IsFalse(show, "optical mode gives no RWR warning");

            // optical fire is unknown until a near miss is seen → after seeing it, AAA_Optical (Visual)
            bool seenBefore = false;
            for (float t = 0f; t < 6f && s.LastNearMissTarget != plane; t += Time.fixedDeltaTime)
            {
                yield return new WaitForFixedUpdate();
                if (s.Mode != SpaagMode.Optical) continue;
                if (s.LastNearMissTarget != plane && s.IsEngaging(plane))
                {
                    tm.Refresh();
                    seenBefore |= tm.CountOf(ThreatCategory.AAA_Optical) > 0;
                }
            }
            Assert.IsFalse(seenBefore, "no optical fire warning before a near miss");
            Assert.AreEqual(plane, s.LastNearMissTarget, $"optical fire near miss ({s.Status})");
            tm.Refresh();
            if (s.IsEngaging(plane))
            {
                var th = tm.Threats.First(x => x.Category == ThreatCategory.AAA_Optical);
                Assert.AreEqual(ThreatDetection.Visual, th.DetectedBy, "near miss seen by eye");
                Assert.AreEqual(EvasionManeuver.Jink, th.RecommendedManeuver);
            }
        }

        [UnityTest]
        public IEnumerator Spaag_Optical_LosesTarget_WhenTerrainBlocks()
        {
            var plane = Plane(new Vector3(0f, 100f, 900f), new Vector3(20f, 0f, 0f), false, 1f);
            var s = Spaag(new Vector3(0f, 600f, 0f), 0.01f, -45f);
            var ok = new bool[1];
            yield return Until(() => s.Mode == SpaagMode.Optical, 4f, ok);
            Assert.IsTrue(ok[0], $"notched target → optical ({s.Status})");
            var wall = Track(GameObject.CreatePrimitive(PrimitiveType.Cube));   // terrain masking (Default layer)
            wall.transform.position = new Vector3(0f, 350f, 450f);
            wall.transform.localScale = new Vector3(400f, 60f, 4f);
            Physics.SyncTransforms();
            Assert.IsFalse(s.OpticalVisible(plane), "behind terrain → not visible optically either");
            yield return Fixed(3);
            Assert.AreNotEqual(SpaagMode.Optical, s.Mode, "terrain masking → optical track lost");
        }

        // ─────────────────────────────────────────────
        //  MANPADS
        // ─────────────────────────────────────────────

        [UnityTest]
        public IEnumerator Manpads_NoWarningBeforeLaunch_IrstIrAfterLaunch()
        {
            var plane = Plane(new Vector3(0f, 800f, 2000f), new Vector3(60f, 0f, 0f));
            var tm = plane.GetComponent<ThreatManager>();
            var site = Manpads(Vector3.zero);
            MissileController launched = null;
            float launchT = -1f, t = 0f;
            site.MissileLaunched += m => { launched = m; launchT = t; };

            yield return Fixed(20);   // search · lock in progress
            t = 20 * Time.fixedDeltaTime;
            Assert.IsTrue(site.IsLocking, $"infrared lock in progress ({site.Status})");
            Assert.IsNull(launched, "no launch before 1.5 s");
            tm.Refresh();
            Assert.AreEqual(0, tm.Count, "before launch: passive infrared → no warning");
            Assert.IsTrue(RwrSymbols.IsPassive(site.GetComponent<Targetable>()), "the gunner doesn't show on RWR");

            while (launched == null && t < 4f)
            {
                yield return new WaitForFixedUpdate();
                t += Time.fixedDeltaTime;
            }
            Assert.IsNotNull(launched, "lock held → launch");
            Assert.GreaterOrEqual(launchT, site.lockTime - 0.3f, "launch after lock time ≈ 1.5 s");
            Assert.AreEqual(ThreatCategory.MANPADS_IR, launched.Category);

            yield return Fixed(3);
            tm.Refresh();
            Assert.IsTrue(launched.IsMotorBurning);
            var th = tm.Threats.First(x => x.Category == ThreatCategory.MANPADS_IR);
            Assert.IsTrue((th.DetectedBy & ThreatDetection.Irst) != 0, "motor plume → IRST");
            Assert.AreEqual(EvasionManeuver.Break, th.RecommendedManeuver, "flares + hard turn advised");
            Assert.IsTrue(tm.Detects(launched));
            Assert.IsTrue(RwrSymbols.MissileShown(launched, tm));
            Assert.AreEqual(RwrSymbols.Ir, RwrSymbols.MissileLabel(launched), "RWR symbol IR");
        }

        [UnityTest]
        public IEnumerator Manpads_Envelope_RangeCeilingAndLineOfSight()
        {
            var site = Manpads(Vector3.zero);
            var near = Plane(new Vector3(0f, 600f, 1500f), Vector3.zero, false);
            var far = Plane(new Vector3(0f, 600f, 3600f), Vector3.zero, false);
            var high = Plane(new Vector3(0f, 2700f, 800f), Vector3.zero, false);
            yield return Fixed(1);
            Assert.IsTrue(site.CanEngage(near));
            Assert.IsFalse(site.CanEngage(far), "beyond 3 km");
            Assert.IsFalse(site.CanEngage(high), "above the 2500 m altitude limit");
            var wall = Track(GameObject.CreatePrimitive(PrimitiveType.Cube));
            wall.transform.position = new Vector3(0f, 300f, 750f);
            wall.transform.localScale = new Vector3(200f, 200f, 4f);
            Physics.SyncTransforms();
            Assert.IsFalse(site.CanEngage(near), "can't lock with the view blocked");
        }

        /// <summary>One flare against a MANPADS fired from the same distance behind · beside the target (ship facing +Z) → check probability.</summary>
        IEnumerator FlareRoll(Vector3 offset, float throttle, float[] chance, bool[] decoyed, float sideBonus = -1f)
        {
            var plane = Plane(new Vector3(0f, 1500f, 0f), new Vector3(0f, 0f, 120f));
            plane.GetComponent<SignatureProfile>().SetThrottleForTest(throttle);
            var d = MissileData.CreateManpads();
            d.exhaust.pointLight = false;
            if (sideBonus >= 0f) { d.flareSideAspectBonus = sideBonus; d.flareResistance = 0f; d.flareSeduceChance = 1f; }
            Vector3 p = plane.Position + offset;
            var m = MissileController.Launch(d, Faction.Enemy, p, Quaternion.LookRotation(plane.Position - p), (plane.Position - p).normalized * 300f, plane, null, 5);
            yield return Fixed(15);
            plane.GetComponent<SignatureProfile>().SetThrottleForTest(throttle);
            Assert.AreEqual(plane, m.target, "infrared tracking");
            var flare = Countermeasure.Spawn(CountermeasureType.Flare, Faction.Player, plane.Position, plane.GetComponent<Rigidbody>().linearVelocity);
            yield return Fixed(3);
            chance[0] = m.LastFlareChance;
            decoyed[0] = m.Decoy == flare;
            Object.Destroy(m.gameObject);
            Object.Destroy(flare.gameObject);
            plane.gameObject.SetActive(false);
        }

        [UnityTest]
        public IEnumerator Manpads_FlareChance_RearFullThrottleLow_SideIdleHigh()
        {
            var cRear = new float[1];
            var cSide = new float[1];
            var dec = new bool[1];
            yield return FlareRoll(new Vector3(0f, 0f, -1200f), 1f, cRear, dec);    // tail · max thrust
            yield return FlareRoll(new Vector3(1200f, 0f, 0f), 0f, cSide, dec);     // side · low thrust
            Assert.GreaterOrEqual(cRear[0], 0f, "a flare check happened");
            Assert.Greater(cSide[0], cRear[0], $"side · low thrust ({cSide[0]:0.00}) > tail · max thrust ({cRear[0]:0.00})");

            // with the probability maxed out it actually transfers to the flare (deception)
            var c = new float[1];
            yield return FlareRoll(new Vector3(1200f, 0f, 0f), 0f, c, dec, 2f);
            Assert.IsTrue(dec[0], $"transferred to the flare (p={c[0]:0.00})");
        }

        // ─────────────────────────────────────────────
        //  AI evasion integration
        // ─────────────────────────────────────────────

        /// <summary>Evasion test ship (same setup as SamEvasionTests + ThreatManager · SignatureProfile).</summary>
        GameObject Ship(AssistLayer layer, Vector3 pos, Vector3 dir, float speed)
        {
            var go = Track(new GameObject("AdShip"));
            go.SetActive(false);
            int pl = LayerMask.NameToLayer(CombatLayers.Player);
            if (pl >= 0) go.layer = pl;
            go.transform.SetPositionAndRotation(pos, Quaternion.LookRotation(dir));
            go.AddComponent<Rigidbody>().mass = 1f;
            go.AddComponent<BoxCollider>().size = new Vector3(2f, 0.6f, 4f);
            go.AddComponent<FlyByWire>();
            var flight = go.AddComponent<ShipFlight>();
            flight.CommandProvider = () => default;
            var t = go.AddComponent<Targetable>();
            t.kind = ContactKind.Player;
            t.faction = Faction.Player;
            go.AddComponent<PlayerHull>();
            go.AddComponent<SignatureProfile>();
            go.AddComponent<ThreatManager>();
            go.AddComponent<CountermeasureDispenser>().pilotControls = false;
            var modes = go.AddComponent<FbwModeController>();
            modes.debugCruiseThrottle = Mathf.Clamp01(speed / flight.speedLimitMax);
            modes.SetFlightMode(FlightMode.Cruise);
            modes.SetAssistLayer(layer);
            go.AddComponent<OverrideLayers>();
            go.AddComponent<TacticalAssistBridge>().udpEnabled = false;
            go.AddComponent<ThreatAdvisor>();
            go.SetActive(true);
            go.GetComponent<Rigidbody>().linearVelocity = dir * speed;
            return go;
        }

        [UnityTest]
        public IEnumerator Ai_ManpadsIrstLaunch_ImmediateFlare_ThenBreakPlan()
        {
            var ship = Ship(AssistLayer.L3_ActiveAI, new Vector3(0f, 900f, 2200f), Vector3.right, 180f);
            var adv = ship.GetComponent<ThreatAdvisor>();
            var disp = ship.GetComponent<CountermeasureDispenser>();
            int flares0 = disp.flares;
            var reactions = new List<string>();
            var plans = new List<string>();
            adv.AirDefenseReaction += (r, _) => reactions.Add(r);
            adv.BreakExecuted += b => { if (b.executed) plans.Add(b.plan); };
            var site = Manpads(Vector3.zero);
            site.missile.flareSeduceChance = 0f;   // this test is about the evasion plan only (if a flare diverts the missile, no hard turn happens)
            yield return Fixed(40);                // FBW mode blending
            var m = site.ForceLaunch(ship.GetComponent<Targetable>());
            Assert.IsNotNull(m);
            yield return Fixed(6);
            Assert.Contains("manpads_irst", reactions, "IRST launch detection → reflex reaction");
            Assert.AreEqual(1, adv.ManpadsReflexCount, "armed right away without NIL");
            Assert.Less(disp.flares, flares0, "immediate flares");

            var ok = new bool[1];
            yield return Until(() => plans.Count > 0 || m == null || m.Done, 8f, ok);
            Assert.IsTrue(plans.Count > 0, "hard turn executed");
            Assert.AreEqual("B+C(IR)", plans[0], "IR: flares + multi-stage hard turn (not notch)");
        }

        [UnityTest]
        public IEnumerator Ai_SpaagLineOfFire_LateralJinks()
        {
            var ship = Ship(AssistLayer.L3_ActiveAI, new Vector3(-500f, 450f, 1100f), Vector3.right, 150f);
            var adv = ship.GetComponent<ThreatAdvisor>();
            adv.aaaJinkEnabled = true;   // off by default — checks the behavior when on
            int flares0 = ship.GetComponent<CountermeasureDispenser>().flares, chaff0 = ship.GetComponent<CountermeasureDispenser>().chaff;
            var dirs = new List<Vector3>();
            adv.BreakExecuted += b => { if (b.executed && b.plan == "J(AAA)") dirs.Add(b.dir); };
            var s = Spaag(Vector3.zero);
            var ok = new bool[1];
            yield return Until(() => adv.AaaJinkCount >= 2, 9f, ok);
            Assert.IsTrue(ok[0], $"AAA line of fire → 2 or more lateral jinks ({s.Status}, jinks {adv.AaaJinkCount})");
            Assert.Less(Vector3.Dot(dirs[0], dirs[1]), 0f, "alternating left/right");
            Assert.AreEqual(flares0, ship.GetComponent<CountermeasureDispenser>().flares, "no flares against AAA");
            Assert.AreEqual(chaff0, ship.GetComponent<CountermeasureDispenser>().chaff, "no chaff against AAA");
        }

        [UnityTest]
        public IEnumerator Ai_Spaag_DefaultOff_NoEvasion_ButThreatStillReported()
        {
            var ship = Ship(AssistLayer.L3_ActiveAI, new Vector3(-500f, 450f, 1100f), Vector3.right, 150f);
            var adv = ship.GetComponent<ThreatAdvisor>();
            var tm = ship.GetComponent<ThreatManager>();
            Assert.IsFalse(adv.aaaJinkEnabled, "AI evasion of AAA is off by default");
            var s = Spaag(Vector3.zero);
            bool sawFire = false;
            for (float t = 0f; t < 8f; t += Time.fixedDeltaTime)
            {
                yield return new WaitForFixedUpdate();
                sawFire |= tm.Threats.Any(x => x.Category == ThreatCategory.AAA_Radar && !float.IsInfinity(x.TimeToImpact));
            }
            Assert.IsTrue(sawFire, $"AAA fire is reported as a threat ({s.Status})");
            Assert.AreEqual(0, adv.AaaJinkCount, "AI doesn't evade AAA");
        }

        [UnityTest]
        public IEnumerator Ai_LayerL1_NoPanic_NoAirDefenseReaction()
        {
            var ship = Ship(AssistLayer.L1_Minimal, new Vector3(-500f, 450f, 1100f), Vector3.right, 150f);
            var adv = ship.GetComponent<ThreatAdvisor>();
            Spaag(Vector3.zero);
            var site = Manpads(new Vector3(0f, 0f, 2500f));
            yield return Fixed(60);
            site.ForceLaunch(ship.GetComponent<Targetable>());
            float t = 0f;
            while (t < 4f) { yield return new WaitForFixedUpdate(); t += Time.fixedDeltaTime; }
            Assert.AreEqual(0, adv.AaaJinkCount, "L1 normally: no AI evasion");
            Assert.AreEqual(0, adv.ManpadsReflexCount);
        }

        // ─────────────────────────────────────────────
        //  AI priority
        // ─────────────────────────────────────────────

        [UnityTest]
        public IEnumerator TargetPriority_ClassifiesAndScoresAirDefense()
        {
            var ship = Ship(AssistLayer.L3_ActiveAI, new Vector3(0f, 600f, 0f), Vector3.forward, 100f);
            var prio = ship.AddComponent<TargetPriority>();
            var nearAaa = Spaag(new Vector3(0f, 0f, 1500f)).GetComponent<Targetable>();
            var farAaa = Spaag(new Vector3(0f, 0f, 6000f)).GetComponent<Targetable>();
            var mp = Manpads(new Vector3(800f, 0f, 1000f)).GetComponent<Targetable>();
            yield return Fixed(2);
            Assert.AreEqual(ThreatType.Spaag, TargetPriority.Classify(nearAaa));
            Assert.AreEqual(ThreatType.Manpads, TargetPriority.Classify(mp));
            Assert.Greater(prio.LocalScore(nearAaa), prio.LocalScore(farAaa), "AAA within range is more urgent");
            StringAssert.Contains("SPAAG", prio.Describe(nearAaa));
            StringAssert.Contains("MANPADS", prio.Describe(mp));
        }
    }
}
