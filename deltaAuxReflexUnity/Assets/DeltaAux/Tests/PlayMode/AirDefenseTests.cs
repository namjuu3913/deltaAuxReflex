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
    /// 지상 방공 (SPAAG · MANPADS) × 위협 관리자(RWR · IRST) × AI 회피.
    ///   SPAAG: 레이더 모드 1차 리드 · 점사 · RWR "AAA" / 노치 · 클러터 → 광학 전환 (레이더 침묵, RWR 무경보, 근접 탄을 본 뒤에만 AAA_Optical)
    ///   MANPADS: 발사 전 무경보 · 1.5 s 적외선 락 → 발사, 모터 연소 중 IRST "IR" / 플레어 확률 (꼬리 · 최대 추력 ↓, 측면 · 저추력 ↑)
    ///   AI: MANPADS IRST 감지 → 즉시 플레어 + 급선회 계획, 대공포 사선 → 측면 요동, 레이어가 막으면 아무것도 안 함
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
            Time.timeScale = 4f;   // 시뮬레이션 시간만 빨리 (물리 틱 그대로)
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

        /// <summary>표적 기체 (Default 레이어 · 구 충돌체 · 등속). threats = ThreatManager(+ SignatureProfile) 붙임.</summary>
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

        /// <summary>조건이 참이 될 때까지 (시뮬레이션 초 한도). 참이면 true.</summary>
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
            Assert.IsTrue(ok[0], $"레이더 락온 ({s.Status})");
            Assert.AreEqual(plane, s.Target);
            Assert.IsTrue(s.RadarLocking(plane));

            // RWR: 대공포 레이더 = AAA (일반 레이더 락이 아님)
            tm.Refresh();
            Assert.AreEqual(1, tm.CountOf(ThreatCategory.AAA_Radar));
            Assert.AreEqual(0, tm.CountOf(ThreatCategory.RadarLock), "대공포 레이더는 AAA로만");
            Assert.AreEqual(ThreatDetection.Rwr, tm.Threats.First(x => x.Category == ThreatCategory.AAA_Radar).DetectedBy);
            Assert.IsTrue(tm.IsSpiked);
            Assert.IsTrue(RwrSymbols.TryAaa(s.GetComponent<Targetable>(), plane.Position, plane, out bool show, out bool locked));
            Assert.IsTrue(show && locked, "RWR AAA 락온 표시");

            // 점사: 연속 사격은 burstTime 이하, 사이에 냉각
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
                    // 1차 예측: 만나는 점 = 추적 위치 + 추적 속도 × 비행 시간
                    Assert.Less(Vector3.Distance(s.LastLead.interceptPoint, s.TrackPosition + s.TrackVelocity * s.LastLead.timeOfFlight), 0.05f);
                }
            }
            Assert.IsTrue(fired, $"사격 ({s.Status})");
            Assert.LessOrEqual(longest, s.burstTime + 2f * Time.fixedDeltaTime, "점사 시간 제한");
            Assert.IsTrue(sawCool, "점사 뒤 냉각");
            Assert.Greater(plane.GetComponent<Dummy>().hits, 0, "등속 표적은 레이더 리드로 맞음");

            tm.Refresh();
            var aaa = tm.Threats.FirstOrDefault(x => x.Category == ThreatCategory.AAA_Radar);
            Assert.AreEqual(EvasionManeuver.Jink, aaa.RecommendedManeuver, "대공포 → 측면 요동 권고");
        }

        [UnityTest]
        public IEnumerator Spaag_NotchOrClutter_SwitchesToOptical_RadarSilent()
        {
            // 높은 곳의 대공포가 내려다봄 (배경 = 지면, 표적 AGL 100 m — 클러터 · 노치 조건)
            var plane = Plane(new Vector3(0f, 100f, 1000f), new Vector3(0f, 0f, -60f), true, 1f);
            var tm = plane.GetComponent<ThreatManager>();
            var s = Spaag(new Vector3(0f, 600f, 0f), 0.01f, -45f);
            var modes = new List<(SpaagMode from, SpaagMode to)>();
            s.ModeChanged += (a, b) => modes.Add((a, b));
            var ok = new bool[1];
            yield return Until(() => s.Mode != SpaagMode.Search, 2f, ok);
            Assert.IsTrue(ok[0], $"접근 중(도플러 큼)이면 레이더로 잡음 ({s.Status})");

            // 빔 기동 (시선 속도 ≈ 0) → 도플러 노치 / 클러터 → 광학
            plane.GetComponent<Rigidbody>().linearVelocity = new Vector3(25f, 0f, 0f);
            yield return Until(() => s.Mode == SpaagMode.Optical, 4f, ok);
            Assert.IsTrue(ok[0], $"광학 전환 ({s.Status})");
            Assert.IsTrue(modes.Any(m => m.to == SpaagMode.Optical), "모드 전환 이벤트");
            Assert.IsFalse(s.Radar.Emitting, "광학 모드: 레이더 침묵");
            Assert.IsFalse(s.RadarLocking(plane));
            Assert.AreEqual(s.opticalRange, s.CurrentRange, "광학 사거리");
            Assert.AreEqual(s.dispersionMoa * s.opticalDispersionMultiplier, s.Guns[0].dispersionMoa, 1e-4f, "광학: 분산 ↑");

            // RWR: AAA 없음
            tm.Refresh();
            Assert.AreEqual(0, tm.CountOf(ThreatCategory.AAA_Radar));
            Assert.IsTrue(RwrSymbols.TryAaa(s.GetComponent<Targetable>(), plane.Position, plane, out bool show, out _));
            Assert.IsFalse(show, "광학 모드는 RWR 무경보");

            // 근접 탄을 보기 전엔 광학 사격도 모름 → 본 뒤 AAA_Optical (Visual)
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
            Assert.IsFalse(seenBefore, "근접 탄 전에는 광학 사격 경보 없음");
            Assert.AreEqual(plane, s.LastNearMissTarget, $"광학 사격 근접 탄 ({s.Status})");
            tm.Refresh();
            if (s.IsEngaging(plane))
            {
                var th = tm.Threats.First(x => x.Category == ThreatCategory.AAA_Optical);
                Assert.AreEqual(ThreatDetection.Visual, th.DetectedBy, "눈으로 본 근접 탄");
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
            Assert.IsTrue(ok[0], $"노치 표적 → 광학 ({s.Status})");
            var wall = Track(GameObject.CreatePrimitive(PrimitiveType.Cube));   // 지형 차폐 (Default 레이어)
            wall.transform.position = new Vector3(0f, 350f, 450f);
            wall.transform.localScale = new Vector3(400f, 60f, 4f);
            Physics.SyncTransforms();
            Assert.IsFalse(s.OpticalVisible(plane), "지형 뒤 → 광학으로도 안 보임");
            yield return Fixed(3);
            Assert.AreNotEqual(SpaagMode.Optical, s.Mode, "지형 차폐 → 광학 추적 상실");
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

            yield return Fixed(20);   // 탐색 · 락 진행 중
            t = 20 * Time.fixedDeltaTime;
            Assert.IsTrue(site.IsLocking, $"적외선 락 진행 ({site.Status})");
            Assert.IsNull(launched, "1.5 s 전엔 발사 안 함");
            tm.Refresh();
            Assert.AreEqual(0, tm.Count, "발사 전: 패시브 적외선 → 경보 없음");
            Assert.IsTrue(RwrSymbols.IsPassive(site.GetComponent<Targetable>()), "사수는 RWR에 안 나옴");

            while (launched == null && t < 4f)
            {
                yield return new WaitForFixedUpdate();
                t += Time.fixedDeltaTime;
            }
            Assert.IsNotNull(launched, "락 유지 → 발사");
            Assert.GreaterOrEqual(launchT, site.lockTime - 0.3f, "락 시간 ≈ 1.5 s 뒤 발사");
            Assert.AreEqual(ThreatCategory.MANPADS_IR, launched.Category);

            yield return Fixed(3);
            tm.Refresh();
            Assert.IsTrue(launched.IsMotorBurning);
            var th = tm.Threats.First(x => x.Category == ThreatCategory.MANPADS_IR);
            Assert.IsTrue((th.DetectedBy & ThreatDetection.Irst) != 0, "모터 화염 → IRST");
            Assert.AreEqual(EvasionManeuver.Break, th.RecommendedManeuver, "플레어 + 급선회 권고");
            Assert.IsTrue(tm.Detects(launched));
            Assert.IsTrue(RwrSymbols.MissileShown(launched, tm));
            Assert.AreEqual(RwrSymbols.Ir, RwrSymbols.MissileLabel(launched), "RWR 기호 IR");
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
            Assert.IsFalse(site.CanEngage(far), "3 km 밖");
            Assert.IsFalse(site.CanEngage(high), "고도 제한 2500 m 위");
            var wall = Track(GameObject.CreatePrimitive(PrimitiveType.Cube));
            wall.transform.position = new Vector3(0f, 300f, 750f);
            wall.transform.localScale = new Vector3(200f, 200f, 4f);
            Physics.SyncTransforms();
            Assert.IsFalse(site.CanEngage(near), "시야가 가리면 락 불가");
        }

        /// <summary>표적(+Z를 보는 기체) 뒤 · 옆에서 같은 거리로 쏜 MANPADS에 플레어 하나 → 판정 확률.</summary>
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
            Assert.AreEqual(plane, m.target, "적외선 추적 중");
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
            yield return FlareRoll(new Vector3(0f, 0f, -1200f), 1f, cRear, dec);    // 꼬리 · 최대 추력
            yield return FlareRoll(new Vector3(1200f, 0f, 0f), 0f, cSide, dec);     // 측면 · 저추력
            Assert.GreaterOrEqual(cRear[0], 0f, "플레어 판정이 일어남");
            Assert.Greater(cSide[0], cRear[0], $"측면 · 저추력({cSide[0]:0.00}) > 꼬리 · 최대 추력({cRear[0]:0.00})");

            // 확률을 끝까지 올리면 실제로 플레어로 전이 (기만)
            var c = new float[1];
            yield return FlareRoll(new Vector3(1200f, 0f, 0f), 0f, c, dec, 2f);
            Assert.IsTrue(dec[0], $"플레어로 전이 (p={c[0]:0.00})");
        }

        // ─────────────────────────────────────────────
        //  AI 회피 연동
        // ─────────────────────────────────────────────

        /// <summary>회피 시험 기체 (SamEvasionTests와 같은 구성 + ThreatManager · SignatureProfile).</summary>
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
            site.missile.flareSeduceChance = 0f;   // 이 시험은 회피 계획만 (플레어 전이로 미사일이 빠지면 급선회가 안 나옴)
            yield return Fixed(40);                // FBW 모드 보간
            var m = site.ForceLaunch(ship.GetComponent<Targetable>());
            Assert.IsNotNull(m);
            yield return Fixed(6);
            Assert.Contains("manpads_irst", reactions, "IRST 발사 감지 → 반사 반응");
            Assert.AreEqual(1, adv.ManpadsReflexCount, "NIL 없이 바로 arm");
            Assert.Less(disp.flares, flares0, "즉시 플레어");

            var ok = new bool[1];
            yield return Until(() => plans.Count > 0 || m == null || m.Done, 8f, ok);
            Assert.IsTrue(plans.Count > 0, "급선회 실행");
            Assert.AreEqual("B+C(IR)", plans[0], "IR: 플레어 + 다단 급선회 (노치 아님)");
        }

        [UnityTest]
        public IEnumerator Ai_SpaagLineOfFire_LateralJinks()
        {
            var ship = Ship(AssistLayer.L3_ActiveAI, new Vector3(-500f, 450f, 1100f), Vector3.right, 150f);
            var adv = ship.GetComponent<ThreatAdvisor>();
            adv.aaaJinkEnabled = true;   // 기본은 끔 — 켰을 때의 동작 확인
            int flares0 = ship.GetComponent<CountermeasureDispenser>().flares, chaff0 = ship.GetComponent<CountermeasureDispenser>().chaff;
            var dirs = new List<Vector3>();
            adv.BreakExecuted += b => { if (b.executed && b.plan == "J(AAA)") dirs.Add(b.dir); };
            var s = Spaag(Vector3.zero);
            var ok = new bool[1];
            yield return Until(() => adv.AaaJinkCount >= 2, 9f, ok);
            Assert.IsTrue(ok[0], $"대공포 사선 → 측면 요동 2회 이상 ({s.Status}, jinks {adv.AaaJinkCount})");
            Assert.Less(Vector3.Dot(dirs[0], dirs[1]), 0f, "좌우 번갈아");
            Assert.AreEqual(flares0, ship.GetComponent<CountermeasureDispenser>().flares, "대공포엔 플레어 안 씀");
            Assert.AreEqual(chaff0, ship.GetComponent<CountermeasureDispenser>().chaff, "대공포엔 채프 안 씀");
        }

        [UnityTest]
        public IEnumerator Ai_Spaag_DefaultOff_NoEvasion_ButThreatStillReported()
        {
            var ship = Ship(AssistLayer.L3_ActiveAI, new Vector3(-500f, 450f, 1100f), Vector3.right, 150f);
            var adv = ship.GetComponent<ThreatAdvisor>();
            var tm = ship.GetComponent<ThreatManager>();
            Assert.IsFalse(adv.aaaJinkEnabled, "대공포 AI 회피는 기본 끔");
            var s = Spaag(Vector3.zero);
            bool sawFire = false;
            for (float t = 0f; t < 8f; t += Time.fixedDeltaTime)
            {
                yield return new WaitForFixedUpdate();
                sawFire |= tm.Threats.Any(x => x.Category == ThreatCategory.AAA_Radar && !float.IsInfinity(x.TimeToImpact));
            }
            Assert.IsTrue(sawFire, $"대공포 사격은 위협으로 보고됨 ({s.Status})");
            Assert.AreEqual(0, adv.AaaJinkCount, "AI는 대공포를 피하지 않음");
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
            Assert.AreEqual(0, adv.AaaJinkCount, "L1 평시: AI 회피 없음");
            Assert.AreEqual(0, adv.ManpadsReflexCount);
        }

        // ─────────────────────────────────────────────
        //  AI 우선순위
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
            Assert.Greater(prio.LocalScore(nearAaa), prio.LocalScore(farAaa), "사거리 안 대공포가 더 급함");
            StringAssert.Contains("SPAAG", prio.Describe(nearAaa));
            StringAssert.Contains("MANPADS", prio.Describe(mp));
        }
    }
}
