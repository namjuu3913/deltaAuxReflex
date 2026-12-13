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
    /// AI target priority (LOCAL rules · fake LLM server · fallback on LLM failure) + automatic missile lock + HUD drawing.
    /// Never calls a real LLM server (fake server at 127.0.0.1:47830 / closed port).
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

        /// <summary>Until the IRST sees the enemy (camera view + sight ray).</summary>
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
            Assert.Fail("IRST did not detect the enemy");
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
            Assert.AreEqual(lnc, priority.Ranking[0], "launcher (in range) > drone");
            Assert.AreEqual(0, priority.RankOf(lnc));
            Assert.AreEqual(2, targeting.MissileLocks.Count, "missiles armed → automatic lock in priority order");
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
                    // E1 = near drone, E2 = launcher (nearest first). The LLM picks the launcher first, missiles only on the launcher
                    string content = "{\\\"order\\\":[\\\"E2\\\",\\\"E1\\\"],\\\"missiles\\\":[\\\"E2\\\"],\\\"why\\\":\\\"E2 keeps firing missiles.\\\"}";
                    byte[] resp = Encoding.UTF8.GetBytes("{\"choices\":[{\"message\":{\"content\":\"" + content + "\"}}]}");
                    ctx.Response.ContentType = "application/json";
                    ctx.Response.OutputStream.Write(resp, 0, resp.Length);
                    ctx.Response.Close();
                }
                catch (System.Exception) { /* listener closed */ }
            }) { IsBackground = true };
            serve.Start();

            AIEndpoints.Override($"http://127.0.0.1:{LlmPort}/v1/chat/completions");
            weapons.Select(Weapon.Missile);
            LlmExchange ex = null;
            priority.LlmExchanged += e => ex = e;
            Assert.IsTrue(priority.Request());
            yield return UntilDone(3f);
            listener.Stop();

            Assert.IsNotNull(body, "request reached the server");
            StringAssert.Contains("json_schema", body);
            StringAssert.Contains("E1 ", body);
            Assert.AreEqual("ok", ex?.status, ex?.status);
            Assert.AreEqual("LLM", priority.Source);
            Assert.AreEqual(lnc, priority.Ranking[0]);
            Assert.AreEqual(1, priority.MissilePick.Count);
            Assert.AreEqual(lnc, priority.MissilePick[0]);
            StringAssert.Contains(lnc.Designation, priority.Reason, "E2 → replaced with the HUD designation");
            Assert.AreEqual(1, targeting.MissileLocks.Count, "only the LLM's pick gets locked");
        }

        [UnityTest]
        public IEnumerator Llm_Unreachable_FallsBackToLocal()
        {
            var bot = Enemy(false, new Vector3(0f, 0f, 200f));
            yield return UntilTracked(bot);
            AIEndpoints.Override($"http://127.0.0.1:{LlmPort + 1}/v1/chat/completions");   // port nobody listens on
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
                Quaternion.LookRotation(Vector3.forward), ship.GetComponent<Targetable>(), Vector3.zero);   // behind → threat arrow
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
            Assert.IsNotNull(pen, "HUD canvas created");
            Assert.Greater(ship.GetComponentsInChildren<UnityEngine.UI.Text>().Length, 5, "text shown");
        }
    }
}
