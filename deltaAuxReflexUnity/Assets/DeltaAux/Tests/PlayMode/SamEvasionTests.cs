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
    /// 실제 대형 SAM(SamSite 레이더 + 지령 유도 + 근접신관 30 m — 최근접점에서 기폭) 대 플레이어 AI 회피 (ThreatAdvisor → FBW).
    /// NIL 서버 없이 L4(조종사 무반응)로 arm. L1 · L2 스윕은 PANIC 자동 회피 상태 (평시엔 AI 회피 없음).
    /// 측정 주의: 선체가 0이 되면 PlayerHull이 스폰 지점으로 리스폰하고 선체를 100으로 되돌림 → 피해는 Damaged, 파괴는 Respawned로 셈.
    /// </summary>
    public sealed class SamEvasionTests
    {
        GameObject ship, site, ridge;
        float prevScale;

        [SetUp]
        public void SetUp()
        {
            prevScale = Time.timeScale;
            Time.timeScale = 8f;   // 시뮬레이션 시간만 빨리 (물리 틱 1/60 s 그대로)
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
            flight.CommandProvider = () => default;   // 조종사 무반응 → L4가 arm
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
            s.launchInterval = 1000f;   // 이 시험은 한 발만
            site.SetActive(true);
            Physics.SyncTransforms();
            return s;
        }

        /// <summary>한 교전 결과.</summary>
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
            yield return Seconds(0.6f);   // 모드 보간 + 레이더 추적
            var m = s.ForceLaunch();
            Assert.IsNotNull(m, "SAM 발사");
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
                if (m != null) o.detDist = Vector3.Distance(m.transform.position, ship.transform.position);   // 리스폰 전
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
        /// 진단용 (수동 실행): 레이어(L1 · L2 · L3 · 예전 방식) × 진행 방향 × 발사 거리 → "[SAMEVAL] …" 로그.
        /// 판정은 하지 않음 — 결과 표는 로그를 모아서.
        /// </summary>
        [UnityTest, Explicit("진단용 스윕 — Test Runner에서 직접 골라 실행")]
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
            // L1 · L2는 평시 AI 회피가 없음 — PANIC 자동 회피 상태로 비교 (L3는 원래 켜짐)
            if (layer != AssistLayer.L3_ActiveAI) ship.GetComponent<FbwModeController>().SetPanicEvasion(1000f);
            var s = Site();
            var o = new Outcome();
            yield return Engage(s, o);
            Debug.Log($"[SAMEVAL] setup={setup} heading={heading} range={range:0} plan={o.plan} survived={!o.destroyed} " +
                      $"undamaged={o.damage <= 0f} damage={o.damage:0} cpa={o.cpa:0.0} detDist={o.detDist:0.0} lost={o.lost} " +
                      $"seduced={o.seduced} chaff={o.chaff} timingErr={o.maxTimingErr:0.000} stages:{o.stages} trace:{o.trace}");
            Assert.Pass();
        }

        /// <summary>근접신관: 유도 없이 직진하는 SAM이 표적 옆(offset m, 반경 30 m 안)을 지나가면 최근접점에서 기폭 (표적이 정지 · 같은 방향 비행).</summary>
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
            Assert.IsTrue(m == null || m.Done, "근접신관 기폭");
            Assert.AreEqual(offset, cpa, 1f, "최근접점에서");
            Assert.Greater(damage, 0f, "반경 안 → 피해");
        }

        /// <summary>
        /// 근접신관 회귀 (유도 추격): 회피 없이 뒤에서 · 옆에서 쫓아오는 실제 SAM은 반드시 최근접점(30 m 안)에서 기폭해 피해를 줌.
        /// 예전 "1.6 m 불발"은 파괴 → 리스폰(선체 100 복구, 스폰 지점 이동)을 측정이 놓친 것이었음.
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
            Assert.IsTrue(o.detonated, "기폭");
            Assert.Greater(o.damage, 0f, "피해 (리스폰으로 선체가 복구돼도 Damaged로 셈)");
            Assert.That(o.detDist, Is.InRange(0f, 31f), "근접신관 반경 안 (최근접점)");
        }

        /// <summary>
        /// L3 A(지형 은폐): 포대와 기체 사이 능선 — 조금만 내려가면 가려짐 → AI가 A+B를 골라 급강하 · 빔,
        /// 포대 레이더 상실 → 지령 유도 끊김 → 피해 없음.
        /// </summary>
        [UnityTest]
        public IEnumerator L3_TerrainMasking_BreaksCommandGuidance()
        {
            yield return new WaitForFixedUpdate();
            int world = LayerMask.NameToLayer(CombatLayers.World);
            if (world < 0) Assert.Ignore("World 레이어 없음");
            // 포대(원점) → 기체(y 1500, z 8000) 시선이 z 5000에서 y 937 — 능선 꼭대기 900: 지금은 보이고 100 m만 내려가면 가려짐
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
            StringAssert.StartsWith("A(terrain)", o.plan, "L3가 지형 은폐를 고름");
            Assert.IsTrue(o.lost, "포대 레이더가 가려져 지령 유도 상실");
            Assert.AreEqual(0f, o.damage, "피해 없음");
        }
    }
}
