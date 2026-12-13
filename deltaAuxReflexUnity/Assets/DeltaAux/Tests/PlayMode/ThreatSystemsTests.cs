using System.Collections;
using System.Collections.Generic;
using System.Linq;
using DeltaAux.Combat;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace DeltaAux.Tests
{
    /// <summary>Pulse-Doppler radar · modular missiles · raycast ballistics · threat manager.</summary>
    public sealed class ThreatSystemsTests
    {
        sealed class Dummy : MonoBehaviour, IDamageable
        {
            public Faction side = Faction.Player;
            public float taken;
            public int hits;
            public Faction Faction => side;
            public bool IsAlive => true;
            public void TakeDamage(float amount, string source) { taken += amount; hits++; }
        }

        readonly List<GameObject> made = new List<GameObject>();

        [TearDown]
        public void TearDown()
        {
            foreach (var g in made) if (g != null) Object.Destroy(g);
            made.Clear();
            foreach (var m in Object.FindObjectsByType<MissileBase>(FindObjectsSortMode.None)) Object.Destroy(m.gameObject);
            foreach (var c in Object.FindObjectsByType<Countermeasure>(FindObjectsSortMode.None)) Object.Destroy(c.gameObject);
            foreach (var f in Object.FindObjectsByType<MissileExhaustFx>(FindObjectsSortMode.None)) Object.Destroy(f.gameObject);
            foreach (var s in Object.FindObjectsByType<SamSite>(FindObjectsSortMode.None)) Object.Destroy(s.gameObject);
        }

        GameObject Track(GameObject g) { made.Add(g); return g; }

        /// <summary>Target (Default layer, sphere collider, constant velocity).</summary>
        Targetable Target(Vector3 pos, Vector3 vel, Faction f = Faction.Player, ContactKind kind = ContactKind.Bot, float radius = 2f)
        {
            var go = Track(new GameObject("Target"));
            go.SetActive(false);
            go.transform.position = pos;
            var rb = go.AddComponent<Rigidbody>();
            rb.useGravity = false;
            rb.linearDamping = 0f;
            go.AddComponent<SphereCollider>().radius = radius;
            go.AddComponent<Dummy>().side = f;
            var t = go.AddComponent<Targetable>();
            t.kind = kind;
            t.faction = f;
            go.SetActive(true);
            rb.linearVelocity = vel;
            return t;
        }

        RadarSensor Radar(Vector3 pos, Vector3 lookAt)
        {
            var go = Track(new GameObject("Radar"));
            go.transform.SetPositionAndRotation(pos, Quaternion.LookRotation(lookAt - pos));
            var r = go.AddComponent<RadarSensor>();
            r.faction = Faction.Enemy;
            r.search = false;
            r.ReseedForTest(7);
            return r;
        }

        void Wall(Vector3 center, Vector3 size)
        {
            var w = Track(GameObject.CreatePrimitive(PrimitiveType.Cube));
            w.transform.position = center;
            w.transform.localScale = size;
            Physics.SyncTransforms();
        }

        static IEnumerator Fixed(int n)
        {
            for (int i = 0; i < n; i++) yield return new WaitForFixedUpdate();
        }

        static IEnumerator Seconds(float s)
        {
            float t = 0f;
            while (t < s) { yield return new WaitForFixedUpdate(); t += Time.fixedDeltaTime; }
        }

        // ─────────────────────────────────────────────
        //  Radar
        // ─────────────────────────────────────────────

        [UnityTest]
        public IEnumerator Radar_TerrainMasking_DropsLockImmediately()
        {
            var t = Target(new Vector3(0f, 1000f, 1500f), Vector3.zero);
            var r = Radar(new Vector3(0f, 1000f, 0f), t.Position);
            Physics.SyncTransforms();
            yield return Fixed(1);
            Assert.IsTrue(r.Lock(t), "locks with a clear line of sight");
            yield return Fixed(2);
            Assert.IsTrue(r.IsTracking);
            Wall(new Vector3(0f, 1000f, 700f), new Vector3(60f, 60f, 2f));
            yield return Fixed(2);
            Assert.IsFalse(r.IsTracking, "lock released immediately when terrain/obstacles block it");
            Assert.AreEqual(RadarLoss.TerrainMasked, r.LastLoss);
            Assert.IsFalse(r.Lock(t), "cannot re-lock while blocked");
        }

        [UnityTest]
        public IEnumerator Radar_DopplerNotch_BeamingOverGround_NotSkyBackground()
        {
            yield return Fixed(1);
            // look-down (background = ground), target AGL 100 m
            var r = Radar(new Vector3(0f, 3000f, 0f), new Vector3(5000f, 100f, 0f));
            var beaming = Target(new Vector3(5000f, 100f, 0f), new Vector3(0f, 0f, 220f));   // perpendicular to the LOS
            var hot = Target(new Vector3(5000f, 100f, 40f), new Vector3(-220f, 0f, 0f));     // coming head-on
            Physics.SyncTransforms();
            var rb = r.Evaluate(beaming);
            Assert.IsTrue(rb.groundBackdrop);
            Assert.IsFalse(rb.detected);
            Assert.AreEqual(RadarLoss.Notched, rb.reason, "beam maneuver + ground background → Doppler notch");
            Assert.IsTrue(r.Evaluate(hot).detected, "high closing speed is visible even over clutter");

            // look-up (background = sky): the same beam maneuver is visible since there is no clutter
            var r2 = Radar(new Vector3(0f, 100f, 0f), new Vector3(5000f, 3000f, 0f));
            var high = Target(new Vector3(5000f, 3000f, 0f), new Vector3(0f, 0f, 220f));
            Physics.SyncTransforms();
            var rh = r2.Evaluate(high);
            Assert.IsFalse(rh.groundBackdrop);
            Assert.IsTrue(rh.detected, "no notch against a sky background");
        }

        [UnityTest]
        public IEnumerator Radar_LookDownClutter_CutsRangeForLowTargets()
        {
            yield return Fixed(1);
            var r = Radar(new Vector3(0f, 4000f, 0f), new Vector3(8000f, 0f, 0f));
            var low = Target(new Vector3(8000f, 50f, 0f), new Vector3(-250f, 0f, 0f));
            var mid = Target(new Vector3(8000f, 2000f, 0f), new Vector3(-250f, 0f, 0f));
            Physics.SyncTransforms();
            var a = r.Evaluate(low);
            var b = r.Evaluate(mid);
            Assert.Greater(a.clutter, 0.9f, "low altitude (150 m or below) + look-down = max clutter");
            Assert.Less(b.clutter, 0.01f, "no clutter at AGL 2000 m");
            Assert.Less(a.effectiveRange, b.effectiveRange * 0.5f, "detection range drops sharply for low targets");
        }

        [UnityTest]
        public IEnumerator Radar_ClutterLowersLockHold()
        {
            yield return Fixed(1);
            var r = Radar(new Vector3(0f, 3000f, 0f), new Vector3(3000f, 60f, 0f));
            r.clutterHoldPerSecond = 0.2f;
            var t = Target(new Vector3(3000f, 60f, 0f), new Vector3(-250f, 0f, 0f));
            Physics.SyncTransforms();
            Assert.IsTrue(r.Lock(t));
            yield return Seconds(4f);
            Assert.IsFalse(r.IsTracking, "a lock doesn't last long in low-altitude clutter (1 s hold probability 0.2)");
            Assert.AreEqual(RadarLoss.Clutter, r.LastLoss);
        }

        [UnityTest]
        public IEnumerator Radar_Chaff_InSameCellAndDoppler_StealsLock()
        {
            var r = Radar(new Vector3(0f, 1000f, 0f), new Vector3(0f, 1300f, 3000f));
            r.chaffSeduceChance = 1f;
            Vector3 los = (new Vector3(0f, 1300f, 3000f) - r.Origin).normalized;
            var t = Target(new Vector3(0f, 1300f, 3000f), los * 50f);   // sky background, slowly receding (not notched)
            Physics.SyncTransforms();
            yield return Fixed(1);
            Assert.IsTrue(r.Lock(t));
            var chaff = Countermeasure.Spawn(CountermeasureType.Chaff, Faction.Player, t.Position, t.Velocity);
            yield return Seconds(0.5f);
            Assert.AreEqual(chaff, r.SeducedBy, "chaff in the same cell · similar Doppler → lock transfer");
            Assert.IsNull(r.LockedTarget);
            Assert.AreEqual(RadarLoss.Chaff, r.LastLoss);
        }

        // ─────────────────────────────────────────────
        //  Missiles
        // ─────────────────────────────────────────────

        static MissileData Inert()
        {
            var d = ScriptableObject.CreateInstance<MissileData>();
            d.seeker = SeekerType.InfraRed;
            d.gravity = false;
            d.launchSpeed = 300f;
            d.boostAccel = d.sustainAccel = 0f;
            d.boostTime = d.sustainTime = 0f;
            d.dragK = 0f;
            d.inducedDrag = 0f;
            d.guidanceDelay = 999f;
            d.fuzeArmTime = 0f;
            d.minSpeed = 0f;
            d.maxFlightTime = 10f;
            d.exhaust.pointLight = false;
            return d;
        }

        [UnityTest]
        public IEnumerator Missile_MotorPhases_SmokeStopsAtBurnout_DetachOnDetonation()
        {
            yield return Fixed(1);
            var d = Inert();
            d.boostTime = 0.3f; d.boostAccel = 200f;
            d.sustainTime = 0.3f; d.sustainAccel = 40f;
            d.dragK = 0.0003f;
            d.gReferenceSpeed = 2000f;
            var m = MissileController.Launch(d, Faction.Enemy, new Vector3(0f, 2000f, 0f), Quaternion.identity, Vector3.zero, null);
            yield return Fixed(3);
            Assert.AreEqual(MotorPhase.Boost, m.Phase);
            Assert.IsTrue(m.IsMotorBurning);
            Assert.IsTrue(m.exhaust.smoke.emission.enabled, "boost: emits smoke");
            Assert.IsTrue(m.exhaust.trail.emitting);
            float vBoost = m.Speed;
            yield return Seconds(0.3f);
            Assert.AreEqual(MotorPhase.Sustain, m.Phase);
            Assert.Less(m.exhaust.smoke.emission.rateOverDistance.constant, d.exhaust.boostSmokePerMeter, "cruise: smoke thins");
            yield return Seconds(0.35f);
            Assert.AreEqual(MotorPhase.Coast, m.Phase);
            Assert.IsFalse(m.IsMotorBurning);
            Assert.IsFalse(m.exhaust.smoke.emission.enabled, "coast: new smoke stops immediately");
            Assert.IsFalse(m.exhaust.trail.emitting);
            Assert.IsFalse(m.exhaust.plume.gameObject.activeSelf, "plume off");
            Assert.Greater(m.Speed, vBoost);
            float v0 = m.Speed, g0 = m.AvailableG;
            yield return Seconds(0.5f);
            Assert.Less(m.Speed, v0, "coast: slowed by drag");
            Assert.Less(m.AvailableG, g0, "available G drops as it slows");

            var fx = m.exhaust;
            m.ShootDown();
            yield return null;
            yield return null;
            Assert.IsTrue(m == null, "missile is gone");
            Assert.IsTrue(fx != null, "trail remains");
            Assert.IsNull(fx.transform.parent, "parent cleared (SetParent(null))");
            Assert.IsTrue(fx.Detached);
        }

        [UnityTest]
        public IEnumerator Missile_ProximityFuze_DetonatesAtClosestApproach()
        {
            yield return Fixed(1);
            var d = Inert();
            d.proximityRadius = 8f;
            d.damage = 100f;
            d.edgeDamageFraction = 0.4f;
            var victim = Target(new Vector3(5f, 1000f, 150f), Vector3.zero, radius: 1f);
            Physics.SyncTransforms();
            Vector3 at = Vector3.zero;
            var m = MissileController.Launch(d, Faction.Enemy, new Vector3(0f, 1000f, 0f), Quaternion.identity, Vector3.zero, null);
            m.Detonated += (mm, hit) => at = mm.transform.position;
            yield return Seconds(1f);
            Assert.IsTrue(m == null || m.Done, "proximity detonation");
            Assert.AreEqual(150f, at.z, 0.5f, "detonates at the CPA, not the moment it entered");
            float expected = 100f * Mathf.Lerp(1f, 0.4f, 5f / 8f);
            Assert.AreEqual(expected, victim.GetComponent<Dummy>().taken, 1.5f, "damage scaled by distance");
        }

        [UnityTest]
        public IEnumerator Missile_ProNav_InterceptsCrossingTarget()
        {
            yield return Fixed(1);
            var d = MissileData.CreateIr();
            d.exhaust.pointLight = false;
            var t = Target(new Vector3(0f, 3000f, 2500f), new Vector3(200f, 0f, 0f));
            Physics.SyncTransforms();
            var m = MissileController.Launch(d, Faction.Enemy, new Vector3(0f, 3000f, 0f), Quaternion.identity, new Vector3(0f, 0f, 250f), t);
            float time = 0f;
            while (m != null && !m.Done && time < 15f) { yield return new WaitForFixedUpdate(); time += Time.fixedDeltaTime; }
            Assert.Greater(t.GetComponent<Dummy>().taken, 0f, "proportional navigation intercepts a crossing target");
            Assert.Less(time, 10f);
        }

        [UnityTest]
        public IEnumerator Missile_Ir_FlareInSeekerView_Seduces()
        {
            yield return Fixed(1);
            var d = MissileData.CreateIr();
            d.flareSeduceChance = 1f;
            d.flareResistance = 0f;
            d.exhaust.pointLight = false;
            var t = Target(new Vector3(0f, 3000f, 2000f), new Vector3(0f, 0f, 150f));
            Physics.SyncTransforms();
            var m = MissileController.Launch(d, Faction.Enemy, new Vector3(0f, 3000f, 0f), Quaternion.identity, new Vector3(0f, 0f, 250f), t);
            int lost = 0;
            m.TargetLost += _ => lost++;
            yield return Seconds(0.4f);
            Assert.AreEqual(t, m.target, "heat tracking");
            var flare = Countermeasure.Spawn(CountermeasureType.Flare, Faction.Player, t.Position, t.Velocity);
            yield return Fixed(3);
            Assert.AreEqual(flare, m.Decoy, "transferred to the flare");
            Assert.IsNull(m.target, "from the pilot's side: the missile lost me");
            Assert.AreEqual(1, lost);
        }

        [UnityTest]
        public IEnumerator Missile_Ir_NoHeatInRange_Loses()
        {
            yield return Fixed(1);
            var d = MissileData.CreateIr();
            d.irLockRange = 500f;   // catches a heat-1 target only within 500 m
            d.exhaust.pointLight = false;
            var t = Target(new Vector3(0f, 3000f, 3000f), Vector3.zero);
            Physics.SyncTransforms();
            var m = MissileController.Launch(d, Faction.Enemy, new Vector3(0f, 3000f, 0f), Quaternion.identity, Vector3.zero, t);
            yield return Seconds(0.5f);
            Assert.IsNull(m.target, "can't track a weak heat signal (same principle as throttle-back deception)");
        }

        // ─────────────────────────────────────────────
        //  Ballistics · lead
        // ─────────────────────────────────────────────

        [UnityTest]
        public IEnumerator Ballistic_FastRounds_DoNotTunnelThroughThinWall()
        {
            var wall = Track(new GameObject("ThinWall"));
            wall.transform.position = new Vector3(0f, 1000f, 300f);
            wall.AddComponent<BoxCollider>().size = new Vector3(30f, 30f, 0.05f);
            var dummy = wall.AddComponent<Dummy>();
            var gunGo = Track(new GameObject("Gun"));
            gunGo.transform.position = new Vector3(0f, 1000f, 0f);
            var gun = gunGo.AddComponent<BallisticWeapon>();
            gun.faction = Faction.Enemy;
            gun.muzzleVelocity = 1500f;   // 30 m per step — 5 cm thick wall
            gun.dispersionMoa = 0f;
            gun.tracerEvery = 1;
            gun.enabled = false;          // manual stepping
            Physics.SyncTransforms();
            yield return null;
            for (int i = 0; i < 5; i++) gun.FireOne(gunGo.transform.position, Vector3.forward);
            Assert.AreEqual(5, gun.TracersActive, "taken from the tracer pool");
            for (int i = 0; i < 50 && gun.RoundsInFlight > 0; i++) gun.Step(0.02f);
            Assert.AreEqual(5, dummy.hits, "segment checks → no missed penetrations");
            Assert.AreEqual(0, gun.TracersActive, "returned to the tracer pool");
        }

        [Test]
        public void LeadSolver_WithDragAndGravity_HitsCrossingTarget()
        {
            Vector3 shooter = new Vector3(0f, 500f, 0f), tPos = new Vector3(0f, 600f, 800f), tVel = new Vector3(150f, 0f, 0f);
            float muzzle = 1000f, k = 0.0004f, g = 9.81f;
            var sol = LeadSolver.Solve(shooter, Vector3.zero, tPos, tVel, Vector3.zero, muzzle, k, g);
            Assert.IsTrue(sol.valid);
            // numerically integrate the round (gravity + quadratic drag)
            Vector3 p = shooter, v = sol.aimDirection * muzzle;
            float t = 0f, dt = 0.0005f, best = float.MaxValue;
            while (t < sol.timeOfFlight * 1.3f)
            {
                v += (Vector3.down * g - v * (k * v.magnitude)) * dt;
                p += v * dt;
                t += dt;
                best = Mathf.Min(best, Vector3.Distance(p, tPos + tVel * t));
            }
            Assert.Less(best, 3f, "a round fired at the lead point meets the target");
            float naiveMiss = Vector3.Distance(tPos + tVel * sol.timeOfFlight, tPos);
            Assert.Greater(naiveMiss, 50f, "(fired without lead it would miss by a lot)");
        }

        // ─────────────────────────────────────────────
        //  Threat manager
        // ─────────────────────────────────────────────

        ThreatManager Player(Vector3 pos, Vector3 vel)
        {
            var t = Target(pos, vel, Faction.Player, ContactKind.Player);
            return t.gameObject.AddComponent<ThreatManager>();
        }

        [UnityTest]
        public IEnumerator Threats_ArhMissile_RwrAndMaws_TtiAndBeamAdvice()
        {
            yield return Fixed(1);
            var tm = Player(new Vector3(0f, 2000f, 0f), new Vector3(0f, 0f, 200f));
            var d = MissileData.CreateArh();
            d.exhaust.pointLight = false;
            Physics.SyncTransforms();
            var m = MissileController.Launch(d, Faction.Enemy, new Vector3(8000f, 2000f, 0f), Quaternion.LookRotation(Vector3.left), Vector3.zero, tm.Self);
            yield return Seconds(1f);
            Assert.IsTrue(m.IsPitbull, "within Pitbull range without datalink → own radar right away");
            Assert.IsTrue(tm.TryGetMostUrgent(out var th));
            Assert.AreEqual(ThreatCategory.ARH_Missile, th.Category);
            Assert.AreEqual(m.transform, th.ThreatSource);
            Assert.IsTrue((th.DetectedBy & ThreatDetection.Rwr) != 0, "ARH seeker emission → RWR");
            Assert.IsTrue((th.DetectedBy & ThreatDetection.Maws) != 0, "burning → MAWS");
            Assert.IsTrue(th.IsMotorBurning);
            Assert.Greater(th.ClosingSpeed, 0f);
            Assert.AreEqual(th.Distance / th.ClosingSpeed, th.TimeToImpact, 0.05f);
            Assert.AreEqual(EvasionManeuver.Beam, th.RecommendedManeuver);
            Assert.IsTrue(th.RecommendTerrainDescent, "AGL 2000 m → advise descending into low-altitude clutter");
            Assert.Less(Mathf.Abs(Vector3.Dot(th.RecommendedEvasion, th.Direction)), 0.2f, "perpendicular to the LOS (beam)");
            Assert.Less(th.RecommendedEvasion.y, 0f);

            // IR: no radar warning, invisible outside MAWS range
            var ir = MissileData.CreateIr();
            ir.exhaust.pointLight = false;
            tm.mawsRange = 1000f;
            tm.mawsCoastRange = 500f;
            MissileController.Launch(ir, Faction.Enemy, new Vector3(0f, 2000f, -3000f), Quaternion.identity, Vector3.zero, tm.Self);
            yield return Fixed(2);
            tm.Refresh();
            Assert.AreEqual(0, tm.CountOf(ThreatCategory.IR_Missile), "IR is passive — not picked up by RWR");
            tm.mawsRange = 10000f;
            tm.Refresh();
            var irInfo = tm.Threats.First(x => x.Category == ThreatCategory.IR_Missile);
            Assert.AreEqual(ThreatDetection.Maws, irInfo.DetectedBy, "detected only by the motor plume (MAWS)");
        }

        [UnityTest]
        public IEnumerator Threats_RadarLock_Spiked()
        {
            yield return Fixed(1);
            var tm = Player(new Vector3(0f, 2000f, 0f), new Vector3(0f, 0f, 200f));
            var r = Radar(new Vector3(0f, 2500f, 15000f), new Vector3(0f, 2000f, 0f));
            Physics.SyncTransforms();
            Assert.IsTrue(r.Lock(tm.Self));
            yield return Fixed(2);
            Assert.IsTrue(tm.IsSpiked);
            Assert.AreEqual(1, tm.CountOf(ThreatCategory.RadarLock));
            var th = tm.Threats.First(x => x.Category == ThreatCategory.RadarLock);
            Assert.AreEqual(r, th.Radar);
            Assert.AreEqual(EvasionManeuver.Beam, th.RecommendedManeuver);
            r.Unlock();
            yield return Fixed(2);
            Assert.IsFalse(tm.IsSpiked);
        }

        [UnityTest]
        public IEnumerator SamSite_CommandGuided_LosesGuidanceWhenRadarDrops()
        {
            yield return Fixed(1);
            var tm = Player(new Vector3(0f, 1500f, 8000f), new Vector3(100f, 0f, 0f));
            var siteGo = Track(new GameObject("SamSite"));
            siteGo.SetActive(false);
            var site = siteGo.AddComponent<SamSite>();
            site.ciws = false;
            siteGo.SetActive(true);
            Physics.SyncTransforms();
            yield return Fixed(1);
            var m = site.ForceLaunch();
            Assert.IsNotNull(m);
            Assert.AreEqual(SeekerType.CommandGuided, m.data.seeker);
            Assert.AreEqual(site.Radar, m.datalink);
            int lost = 0;
            m.TargetLost += _ => lost++;
            yield return Seconds(0.5f);
            Assert.AreEqual(GuidanceSource.Datalink, m.Source);
            Assert.AreEqual(1, tm.CountOf(ThreatCategory.SAM_Heavy));
            Assert.IsTrue(tm.Threats.First(x => x.Category == ThreatCategory.SAM_Heavy).IsActiveTerminal, "site radar is command guiding");
            Assert.IsTrue(tm.IsSpiked, "site tracking radar also shows on RWR");

            site.Radar.Emitting = false;   // site radar loses the target (same effect as terrain · notch · destruction)
            yield return Fixed(3);
            Assert.AreEqual(GuidanceSource.Memory, m.Source, "briefly on the last estimated position");
            yield return Seconds(m.data.memoryTime + 0.3f);
            Assert.IsTrue(m == null || m.Source == GuidanceSource.None);
            Assert.AreEqual(1, lost, "command guidance lost = evasion success");
        }
    }
}
