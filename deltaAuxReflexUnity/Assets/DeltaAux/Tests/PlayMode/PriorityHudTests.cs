using System.Collections;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Threading;
using DeltaAux.AI;
using DeltaAux.Combat;
using DeltaAux.Flight;
using DeltaAux.Hud;
using DeltaAux.Input;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace DeltaAux.Tests
{
    /// <summary>
    /// AI 우선순위 (LOCAL 규칙 · LLM 가짜 서버 · LLM 실패 시 대체) + 미사일 자동 락온 + HUD 그리기.
    /// 실제 LLM 서버에는 요청하지 않는다 (127.0.0.1:47830 가짜 서버 / 닫힌 포트).
    /// </summary>
    public sealed class PriorityHudTests
    {
        const int LlmPort = 47830;
        GameObject ship;
        TargetPriority priority;
        ShipTargeting targeting;
        ShipWeapons weapons;
        PilotCommand cmd;
        readonly List<GameObject> spawned = new List<GameObject>();

        [SetUp]
        public void SetUp()
        {
            ship = new GameObject("TestShip");
            ship.SetActive(false);
            int pl = LayerMask.NameToLayer(CombatLayers.Player);
            if (pl >= 0) ship.layer = pl;
            ship.AddComponent<Rigidbody>().mass = 1f;
            ship.AddComponent<BoxCollider>().size = new Vector3(2f, 0.6f, 4f);
            ship.AddComponent<FlyByWire>();
            ship.AddComponent<ShipFlight>().CommandProvider = () => cmd;
            var t = ship.AddComponent<Targetable>();
            t.kind = ContactKind.Player;
            t.faction = Faction.Player;
            ship.AddComponent<PlayerHull>();
            var rig = new GameObject("Rig");
            rig.transform.SetParent(ship.transform, false);
            rig.transform.localPosition = new Vector3(0f, 0.15f, 0.5f);
            var cam = new GameObject("Cam").AddComponent<Camera>();
            cam.transform.SetParent(rig.transform, false);
            cam.fieldOfView = 80f;
            cam.farClipPlane = 5000f;
            targeting = ship.AddComponent<ShipTargeting>();
            targeting.aimOrigin = rig.transform;
            targeting.viewCamera = cam;
            weapons = ship.AddComponent<ShipWeapons>();
            priority = ship.AddComponent<TargetPriority>();
            var hud = ship.AddComponent<TacticalHud>();
            hud.rig = rig.transform;
            hud.viewCamera = cam;
            ship.SetActive(true);
            cmd = default;
        }

        [TearDown]
        public void TearDown()
        {
            AIEndpoints.Override(null);
            foreach (var t in Object.FindObjectsByType<Targetable>(FindObjectsSortMode.None)) Object.Destroy(t.gameObject);
            foreach (var g in spawned) if (g != null) Object.Destroy(g);
            spawned.Clear();
        }

        Targetable Enemy(bool launcher, Vector3 pos)
        {
            var go = new GameObject(launcher ? "Launcher" : "Bot");
            go.SetActive(false);
            int el = LayerMask.NameToLayer(CombatLayers.Enemy);
            if (el >= 0) go.layer = el;
            go.AddComponent<Rigidbody>().useGravity = false;
            go.AddComponent<SphereCollider>().radius = launcher ? 2.6f : 1.5f;
            var t = go.AddComponent<Targetable>();
            t.kind = launcher ? ContactKind.Launcher : ContactKind.Bot;
            EnemyBot e;
            if (launcher)
            {
                var l = go.AddComponent<EnemyLauncher>();
                l.UseLauncherDefaults();
                l.firstLaunchDelay = 999f;
                e = l;
            }
            else e = go.AddComponent<EnemyBot>();
            e.approachForce = e.orbitForce = e.evadeForce = e.distanceSpring = 0f;
            go.transform.position = pos;
            go.SetActive(true);
            return t;
        }

        /// <summary>IRST가 적을 볼 때까지 (카메라 시야 + 시야 레이).</summary>
        IEnumerator UntilTracked(params Targetable[] ts)
        {
            float end = Time.realtimeSinceStartup + 2f;
            while (Time.realtimeSinceStartup < end)
            {
                bool all = true;
                foreach (var t in ts) all &= targeting.IsIrstTracked(t);
                if (all) yield break;
                yield return null;
            }
            Assert.Fail("IRST가 적을 감지하지 못함");
        }

        IEnumerator UntilDone(float timeout)
        {
            float end = Time.realtimeSinceStartup + timeout;
            while (priority.Pending && Time.realtimeSinceStartup < end) yield return null;
        }

        [UnityTest]
        public IEnumerator Local_RanksLauncherFirst_AndAutoLocksOnMissileWeapon()
        {
            priority.llmEnabled = false;
            var bot = Enemy(false, new Vector3(-20f, 0f, 200f));
            var lnc = Enemy(true, new Vector3(30f, 10f, 320f));
            yield return UntilTracked(bot, lnc);
            weapons.Select(Weapon.Missile);
            Assert.IsTrue(priority.Request());
            yield return UntilDone(2f);
            Assert.AreEqual("LOCAL", priority.Source);
            Assert.AreEqual(lnc, priority.Ranking[0], "런처(사거리 안) > 드론");
            Assert.AreEqual(0, priority.RankOf(lnc));
            Assert.AreEqual(2, targeting.MissileLocks.Count, "미사일 무장 → 순위대로 자동 락온");
        }

        [UnityTest]
        public IEnumerator Llm_OrderAndMissilePick_AreApplied()
        {
            var bot = Enemy(false, new Vector3(-20f, 0f, 200f));
            var lnc = Enemy(true, new Vector3(30f, 10f, 320f));
            yield return UntilTracked(bot, lnc);

            string body = null;
            using var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{LlmPort}/");
            listener.Start();
            var serve = new Thread(() =>
            {
                try
                {
                    var ctx = listener.GetContext();
                    using (var rd = new System.IO.StreamReader(ctx.Request.InputStream)) body = rd.ReadToEnd();
                    // E1 = 가까운 드론, E2 = 런처 (가까운 순). LLM은 런처를 먼저, 미사일은 런처에만
                    string content = "{\\\"order\\\":[\\\"E2\\\",\\\"E1\\\"],\\\"missiles\\\":[\\\"E2\\\"],\\\"why\\\":\\\"E2 keeps firing missiles.\\\"}";
                    byte[] resp = Encoding.UTF8.GetBytes("{\"choices\":[{\"message\":{\"content\":\"" + content + "\"}}]}");
                    ctx.Response.ContentType = "application/json";
                    ctx.Response.OutputStream.Write(resp, 0, resp.Length);
                    ctx.Response.Close();
                }
                catch (System.Exception) { /* 리스너 종료 */ }
            }) { IsBackground = true };
            serve.Start();

            AIEndpoints.Override($"http://127.0.0.1:{LlmPort}/v1/chat/completions");
            weapons.Select(Weapon.Missile);
            LlmExchange ex = null;
            priority.LlmExchanged += e => ex = e;
            Assert.IsTrue(priority.Request());
            yield return UntilDone(3f);
            listener.Stop();

            Assert.IsNotNull(body, "요청이 서버에 도착");
            StringAssert.Contains("json_schema", body);
            StringAssert.Contains("E1 ", body);
            Assert.AreEqual("ok", ex?.status, ex?.status);
            Assert.AreEqual("LLM", priority.Source);
            Assert.AreEqual(lnc, priority.Ranking[0]);
            Assert.AreEqual(1, priority.MissilePick.Count);
            Assert.AreEqual(lnc, priority.MissilePick[0]);
            StringAssert.Contains(lnc.Designation, priority.Reason, "E2 → HUD 지정명으로 바꿈");
            Assert.AreEqual(1, targeting.MissileLocks.Count, "LLM이 고른 것만 락온");
        }

        [UnityTest]
        public IEnumerator Llm_Unreachable_FallsBackToLocal()
        {
            var bot = Enemy(false, new Vector3(0f, 0f, 200f));
            yield return UntilTracked(bot);
            AIEndpoints.Override($"http://127.0.0.1:{LlmPort + 1}/v1/chat/completions");   // 아무도 안 듣는 포트
            priority.llmTimeout = 0.5f;
            LlmExchange ex = null;
            priority.LlmExchanged += e => ex = e;
            Assert.IsTrue(priority.Request());
            yield return UntilDone(3f);
            Assert.IsNotNull(ex);
            StringAssert.StartsWith("fail", ex.status);
            Assert.AreEqual("LOCAL", priority.Source);
            Assert.AreEqual(bot, priority.Ranking[0]);
        }

        [UnityTest]
        public IEnumerator Hud_DrawsEveryElementWithoutErrors()
        {
            priority.llmEnabled = false;
            var bot = Enemy(false, new Vector3(0f, 0f, 150f));
            var lnc = Enemy(true, new Vector3(40f, 20f, 350f));
            HomingMissile.Launch(MissileSpec.Enemy(), Faction.Enemy, new Vector3(-30f, 0f, 260f),
                Quaternion.LookRotation(Vector3.back), ship.GetComponent<Targetable>(), Vector3.zero);
            HomingMissile.Launch(MissileSpec.Enemy(), Faction.Enemy, new Vector3(0f, 0f, -200f),
                Quaternion.LookRotation(Vector3.forward), ship.GetComponent<Targetable>(), Vector3.zero);   // 뒤 → 위협 화살표
            yield return UntilTracked(bot, lnc);
            cmd = new PilotCommand { lockOn = true, pitch = 0.3f, roll = 0.4f };
            for (int i = 0; i < 20; i++) yield return null;
            priority.Request();
            yield return UntilDone(1f);
            weapons.Select(Weapon.Rifle);
            for (int i = 0; i < 10; i++) yield return null;
            ship.GetComponent<PlayerHull>().TakeDamage(10f, "test");
            for (int i = 0; i < 10; i++) yield return null;
            var pen = ship.GetComponentInChildren<HudPen>();
            Assert.IsNotNull(pen, "HUD 캔버스 생성");
            Assert.Greater(ship.GetComponentsInChildren<UnityEngine.UI.Text>().Length, 5, "글자 표시");
        }
    }
}
