using System.Collections;
using System.Collections.Generic;
using System.Linq;
using DeltaAux.Combat;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace DeltaAux.Tests
{
    /// <summary>펄스 도플러 레이더 · 모듈형 미사일 · 레이캐스트 탄도 · 위협 관리자.</summary>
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

        /// <summary>표적 (Default 레이어, 구 충돌체, 등속).</summary>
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
        //  레이더
        // ─────────────────────────────────────────────

        [UnityTest]
        public IEnumerator Radar_TerrainMasking_DropsLockImmediately()
        {
            var t = Target(new Vector3(0f, 1000f, 1500f), Vector3.zero);
            var r = Radar(new Vector3(0f, 1000f, 0f), t.Position);
            Physics.SyncTransforms();
            yield return Fixed(1);
            Assert.IsTrue(r.Lock(t), "시야가 트이면 락온");
            yield return Fixed(2);
            Assert.IsTrue(r.IsTracking);
            Wall(new Vector3(0f, 1000f, 700f), new Vector3(60f, 60f, 2f));
            yield return Fixed(2);
            Assert.IsFalse(r.IsTracking, "지형/장애물이 가리면 즉시 락 해제");
            Assert.AreEqual(RadarLoss.TerrainMasked, r.LastLoss);
            Assert.IsFalse(r.Lock(t), "가려진 동안 다시 락온 불가");
        }

        [UnityTest]
        public IEnumerator Radar_DopplerNotch_BeamingOverGround_NotSkyBackground()
        {
            yield return Fixed(1);
            // 내려다봄 (배경 = 지면), 표적 AGL 100 m
            var r = Radar(new Vector3(0f, 3000f, 0f), new Vector3(5000f, 100f, 0f));
            var beaming = Target(new Vector3(5000f, 100f, 0f), new Vector3(0f, 0f, 220f));   // 시선에 수직
            var hot = Target(new Vector3(5000f, 100f, 40f), new Vector3(-220f, 0f, 0f));     // 정면으로 다가옴
            Physics.SyncTransforms();
            var rb = r.Evaluate(beaming);
            Assert.IsTrue(rb.groundBackdrop);
            Assert.IsFalse(rb.detected);
            Assert.AreEqual(RadarLoss.Notched, rb.reason, "빔 기동 + 지면 배경 → 도플러 노치");
            Assert.IsTrue(r.Evaluate(hot).detected, "접근 속도가 크면 클러터 위에서도 보임");

            // 올려다봄 (배경 = 하늘): 같은 빔 기동이어도 클러터가 없으니 보임
            var r2 = Radar(new Vector3(0f, 100f, 0f), new Vector3(5000f, 3000f, 0f));
            var high = Target(new Vector3(5000f, 3000f, 0f), new Vector3(0f, 0f, 220f));
            Physics.SyncTransforms();
            var rh = r2.Evaluate(high);
            Assert.IsFalse(rh.groundBackdrop);
            Assert.IsTrue(rh.detected, "하늘 배경이면 노치 없음");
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
            Assert.Greater(a.clutter, 0.9f, "저공(150 m 이하) + 내려다봄 = 클러터 최대");
            Assert.Less(b.clutter, 0.01f, "AGL 2000 m는 클러터 없음");
            Assert.Less(a.effectiveRange, b.effectiveRange * 0.5f, "저공 표적 탐지 거리 급감");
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
            Assert.IsFalse(r.IsTracking, "저공 클러터 속에서는 락이 오래 못 감 (1초 유지 확률 0.2)");
            Assert.AreEqual(RadarLoss.Clutter, r.LastLoss);
        }

        [UnityTest]
        public IEnumerator Radar_Chaff_InSameCellAndDoppler_StealsLock()
        {
            var r = Radar(new Vector3(0f, 1000f, 0f), new Vector3(0f, 1300f, 3000f));
            r.chaffSeduceChance = 1f;
            Vector3 los = (new Vector3(0f, 1300f, 3000f) - r.Origin).normalized;
            var t = Target(new Vector3(0f, 1300f, 3000f), los * 50f);   // 하늘 배경, 천천히 멀어짐 (노치 아님)
            Physics.SyncTransforms();
            yield return Fixed(1);
            Assert.IsTrue(r.Lock(t));
            var chaff = Countermeasure.Spawn(CountermeasureType.Chaff, Faction.Player, t.Position, t.Velocity);
            yield return Seconds(0.5f);
            Assert.AreEqual(chaff, r.SeducedBy, "채프가 같은 셀 · 비슷한 도플러 → 락 전이");
            Assert.IsNull(r.LockedTarget);
            Assert.AreEqual(RadarLoss.Chaff, r.LastLoss);
        }

        // ─────────────────────────────────────────────
        //  미사일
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
            Assert.IsTrue(m.exhaust.smoke.emission.enabled, "부스트: 연기 방출");
            Assert.IsTrue(m.exhaust.trail.emitting);
            float vBoost = m.Speed;
            yield return Seconds(0.3f);
            Assert.AreEqual(MotorPhase.Sustain, m.Phase);
            Assert.Less(m.exhaust.smoke.emission.rateOverDistance.constant, d.exhaust.boostSmokePerMeter, "순항: 연기가 옅어짐");
            yield return Seconds(0.35f);
            Assert.AreEqual(MotorPhase.Coast, m.Phase);
            Assert.IsFalse(m.IsMotorBurning);
            Assert.IsFalse(m.exhaust.smoke.emission.enabled, "활공: 새 연기 즉시 중단");
            Assert.IsFalse(m.exhaust.trail.emitting);
            Assert.IsFalse(m.exhaust.plume.gameObject.activeSelf, "화염 꺼짐");
            Assert.Greater(m.Speed, vBoost);
            float v0 = m.Speed, g0 = m.AvailableG;
            yield return Seconds(0.5f);
            Assert.Less(m.Speed, v0, "활공: 항력으로 감속");
            Assert.Less(m.AvailableG, g0, "느려지면 가용 G도 감소");

            var fx = m.exhaust;
            m.ShootDown();
            yield return null;
            yield return null;
            Assert.IsTrue(m == null, "미사일은 사라짐");
            Assert.IsTrue(fx != null, "후연은 남음");
            Assert.IsNull(fx.transform.parent, "부모 해제 (SetParent(null))");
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
            Assert.IsTrue(m == null || m.Done, "근접 기폭");
            Assert.AreEqual(150f, at.z, 0.5f, "들어온 순간이 아니라 최근접점(CPA)에서 기폭");
            float expected = 100f * Mathf.Lerp(1f, 0.4f, 5f / 8f);
            Assert.AreEqual(expected, victim.GetComponent<Dummy>().taken, 1.5f, "거리 비례 피해");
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
            Assert.Greater(t.GetComponent<Dummy>().taken, 0f, "비례항법으로 가로지르는 표적 요격");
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
            Assert.AreEqual(t, m.target, "열추적 중");
            var flare = Countermeasure.Spawn(CountermeasureType.Flare, Faction.Player, t.Position, t.Velocity);
            yield return Fixed(3);
            Assert.AreEqual(flare, m.Decoy, "플레어로 전이");
            Assert.IsNull(m.target, "조종사 입장: 미사일이 나를 놓침");
            Assert.AreEqual(1, lost);
        }

        [UnityTest]
        public IEnumerator Missile_Ir_NoHeatInRange_Loses()
        {
            yield return Fixed(1);
            var d = MissileData.CreateIr();
            d.irLockRange = 500f;   // 열 1 표적을 500 m 안에서만 잡음
            d.exhaust.pointLight = false;
            var t = Target(new Vector3(0f, 3000f, 3000f), Vector3.zero);
            Physics.SyncTransforms();
            var m = MissileController.Launch(d, Faction.Enemy, new Vector3(0f, 3000f, 0f), Quaternion.identity, Vector3.zero, t);
            yield return Seconds(0.5f);
            Assert.IsNull(m.target, "열 신호가 약하면 추적 못 함 (추력 감소 기만과 같은 원리)");
        }

        // ─────────────────────────────────────────────
        //  탄도 · 리드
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
            gun.muzzleVelocity = 1500f;   // 스텝당 30 m — 두께 5 cm 벽
            gun.dispersionMoa = 0f;
            gun.tracerEvery = 1;
            gun.enabled = false;          // 수동 스텝
            Physics.SyncTransforms();
            yield return null;
            for (int i = 0; i < 5; i++) gun.FireOne(gunGo.transform.position, Vector3.forward);
            Assert.AreEqual(5, gun.TracersActive, "예광탄 풀에서 꺼냄");
            for (int i = 0; i < 50 && gun.RoundsInFlight > 0; i++) gun.Step(0.02f);
            Assert.AreEqual(5, dummy.hits, "구간 판정 → 관통 누락 없음");
            Assert.AreEqual(0, gun.TracersActive, "예광탄 풀로 반납");
        }

        [Test]
        public void LeadSolver_WithDragAndGravity_HitsCrossingTarget()
        {
            Vector3 shooter = new Vector3(0f, 500f, 0f), tPos = new Vector3(0f, 600f, 800f), tVel = new Vector3(150f, 0f, 0f);
            float muzzle = 1000f, k = 0.0004f, g = 9.81f;
            var sol = LeadSolver.Solve(shooter, Vector3.zero, tPos, tVel, Vector3.zero, muzzle, k, g);
            Assert.IsTrue(sol.valid);
            // 탄을 수치 적분 (중력 + 2차 항력)
            Vector3 p = shooter, v = sol.aimDirection * muzzle;
            float t = 0f, dt = 0.0005f, best = float.MaxValue;
            while (t < sol.timeOfFlight * 1.3f)
            {
                v += (Vector3.down * g - v * (k * v.magnitude)) * dt;
                p += v * dt;
                t += dt;
                best = Mathf.Min(best, Vector3.Distance(p, tPos + tVel * t));
            }
            Assert.Less(best, 3f, "리드 조준점으로 쏜 탄이 표적과 만남");
            float naiveMiss = Vector3.Distance(tPos + tVel * sol.timeOfFlight, tPos);
            Assert.Greater(naiveMiss, 50f, "(리드 없이 쐈다면 크게 빗나감)");
        }

        // ─────────────────────────────────────────────
        //  위협 관리자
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
            Assert.IsTrue(m.IsPitbull, "데이터링크 없이 Pitbull 거리 안 → 바로 자체 레이더");
            Assert.IsTrue(tm.TryGetMostUrgent(out var th));
            Assert.AreEqual(ThreatCategory.ARH_Missile, th.Category);
            Assert.AreEqual(m.transform, th.ThreatSource);
            Assert.IsTrue((th.DetectedBy & ThreatDetection.Rwr) != 0, "ARH 탐색기 송신 → RWR");
            Assert.IsTrue((th.DetectedBy & ThreatDetection.Maws) != 0, "연소 중 → MAWS");
            Assert.IsTrue(th.IsMotorBurning);
            Assert.Greater(th.ClosingSpeed, 0f);
            Assert.AreEqual(th.Distance / th.ClosingSpeed, th.TimeToImpact, 0.05f);
            Assert.AreEqual(EvasionManeuver.Beam, th.RecommendedManeuver);
            Assert.IsTrue(th.RecommendTerrainDescent, "AGL 2000 m → 저공 클러터로 하강 권고");
            Assert.Less(Mathf.Abs(Vector3.Dot(th.RecommendedEvasion, th.Direction)), 0.2f, "시선에 수직 (빔)");
            Assert.Less(th.RecommendedEvasion.y, 0f);

            // IR: 레이더 경보 없음, MAWS 거리 밖이면 안 보임
            var ir = MissileData.CreateIr();
            ir.exhaust.pointLight = false;
            tm.mawsRange = 1000f;
            tm.mawsCoastRange = 500f;
            MissileController.Launch(ir, Faction.Enemy, new Vector3(0f, 2000f, -3000f), Quaternion.identity, Vector3.zero, tm.Self);
            yield return Fixed(2);
            tm.Refresh();
            Assert.AreEqual(0, tm.CountOf(ThreatCategory.IR_Missile), "IR은 패시브 — RWR에 안 잡힘");
            tm.mawsRange = 10000f;
            tm.Refresh();
            var irInfo = tm.Threats.First(x => x.Category == ThreatCategory.IR_Missile);
            Assert.AreEqual(ThreatDetection.Maws, irInfo.DetectedBy, "모터 화염(MAWS)으로만 감지");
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
            Assert.IsTrue(tm.Threats.First(x => x.Category == ThreatCategory.SAM_Heavy).IsActiveTerminal, "포대 레이더가 지령 유도 중");
            Assert.IsTrue(tm.IsSpiked, "포대 추적 레이더도 RWR에 보임");

            site.Radar.Emitting = false;   // 포대 레이더가 표적을 잃음 (지형 · 노치 · 파괴와 같은 효과)
            yield return Fixed(3);
            Assert.AreEqual(GuidanceSource.Memory, m.Source, "잠깐은 마지막 추정 위치로");
            yield return Seconds(m.data.memoryTime + 0.3f);
            Assert.IsTrue(m == null || m.Source == GuidanceSource.None);
            Assert.AreEqual(1, lost, "지령 유도 상실 = 회피 성공");
        }
    }
}
