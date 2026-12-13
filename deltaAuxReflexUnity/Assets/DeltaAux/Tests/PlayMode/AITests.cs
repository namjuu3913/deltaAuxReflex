using System.Collections;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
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
    /// AI intervention · EEG · NIL checks. Uses 47xxx ports + fake servers so they never mix with real servers (NIL 4300 / BCI 5007).
    /// </summary>
    public sealed class AITests
    {
        const int NilPort = 47300, BciPort = 47007;
        readonly List<GameObject> spawned = new List<GameObject>();
        PilotCommand cmd;

        [TearDown]
        public void TearDown()
        {
            foreach (var t in Object.FindObjectsByType<Targetable>(FindObjectsSortMode.None)) Object.Destroy(t.gameObject);
            foreach (var g in spawned) if (g != null) Object.Destroy(g);
            spawned.Clear();
        }

        /// <summary>
        /// Creates it inactive, changes ports etc., then enables it (so AddComponent does not immediately open the default port).
        /// ai = true adds OverrideLayers · TacticalAssistBridge · ThreatAdvisor (no NIL — L4 works without NIL).
        /// </summary>
        GameObject Ship(bool ai, System.Action<GameObject> configure = null)
        {
            var go = new GameObject("TestShip");
            go.SetActive(false);
            int pl = LayerMask.NameToLayer(CombatLayers.Player);
            if (pl >= 0) go.layer = pl;
            go.AddComponent<Rigidbody>().mass = 1f;
            go.AddComponent<BoxCollider>().size = new Vector3(2f, 0.6f, 4f);
            go.AddComponent<FlyByWire>();
            var flight = go.AddComponent<ShipFlight>();
            flight.CommandProvider = () => cmd;
            var t = go.AddComponent<Targetable>();
            t.kind = ContactKind.Player;
            t.faction = Faction.Player;
            go.AddComponent<PlayerHull>();
            if (ai)
            {
                go.AddComponent<OverrideLayers>();
                go.AddComponent<TacticalAssistBridge>().udpEnabled = false;
                go.AddComponent<ThreatAdvisor>();
            }
            configure?.Invoke(go);
            go.SetActive(true);
            spawned.Add(go);
            cmd = default;
            return go;
        }

        static IEnumerator Seconds(float s)
        {
            float end = Time.time + s;
            while (Time.time < end) yield return new WaitForFixedUpdate();
        }

        static IEnumerator Until(System.Func<bool> cond, float timeout)
        {
            float end = Time.realtimeSinceStartup + timeout;
            while (!cond() && Time.realtimeSinceStartup < end) yield return null;
        }

        static string EegJson(bool calibrated, float panic, bool eligible, string label) =>
            "{\"v\":1,\"panic\":" + panic.ToString(System.Globalization.CultureInfo.InvariantCulture) +
            ",\"relax\":0.1,\"load\":0.4,\"label\":\"" + label + "\",\"gated\":false,\"calibrated\":" + (calibrated ? "true" : "false") +
            ",\"override\":{\"eligible\":" + (eligible ? "true" : "false") + ",\"level\":0.81,\"held_s\":2.3,\"latched\":false," +
            "\"reason\":\"pilot EEG panic 0.81 above 0.70 for 2.3 s\"},\"soft\":{\"readiness\":0.7}}";

        // ─────────────────────────────────────────────

        [Test]
        public void MiniJson_ParsesAndSerializes()
        {
            var d = MiniJson.ParseObject("{\"a\":1.5,\"b\":[1,\"x\",true,null],\"c\":{\"d\":\"\\u00e9\\n\"}}");
            Assert.AreEqual(1.5, d.Num("a"));
            Assert.AreEqual(4, d.Arr("b").Count);
            Assert.AreEqual("é\n", d.Obj("c").Str("d"));
            var back = MiniJson.ParseObject(MiniJson.Serialize(d));
            Assert.AreEqual("x", back.Arr("b")[1]);
            Assert.IsNull(MiniJson.Parse("{broken"));
        }

        [Test]
        public void AssistBridge_PilotAxisWins_AiFillsTheRest()
        {
            var ship = Ship(ai: true);
            var b = ship.GetComponent<TacticalAssistBridge>();
            b.TriggerEvade(new Vector3(1f, 0f, 0f), Vector3.zero, 1f);
            b.Blend(new Vector3(0f, 0f, 1f), Vector3.zero, 0.02f, out var t, out _);
            Assert.AreEqual(1f, t.x, 1e-3f, "axes the pilot is not using get AI evasion");
            Assert.AreEqual(1f, t.z, 1e-3f, "the pilot's axis is unchanged");
            b.Blend(new Vector3(-1f, 0f, 0f), Vector3.zero, 0.02f, out t, out _);
            Assert.AreEqual(-1f, t.x, 1e-3f, "if the pilot uses the same axis, the pilot wins (even during evasion)");
            b.aiEnabled = false;
            b.Blend(Vector3.zero, Vector3.zero, 0.02f, out t, out _);
            Assert.AreEqual(0f, t.x, 1e-3f, "turning AI off gives pilot-only control immediately");
        }

        [UnityTest]
        public IEnumerator Eeg_DrivesBioState_AndJustifiesOverride_ThenDropsOnLinkLoss()
        {
            var ship = Ship(ai: true, go =>
            {
                var r = go.AddComponent<BCIStateReceiver>();
                r.port = BciPort;
            });
            var flight = ship.GetComponent<ShipFlight>();
            var eeg = ship.GetComponent<BCIStateReceiver>();
            using var tx = new UdpClient();
            byte[] pkt = Encoding.UTF8.GetBytes(EegJson(true, 0.81f, true, "PANIC"));
            for (int i = 0; i < 5; i++)
            {
                tx.Send(pkt, pkt.Length, "127.0.0.1", BciPort);
                yield return null;
            }
            yield return Until(() => eeg.Online, 1f);
            Assert.IsTrue(eeg.Online, "UDP received");
            Assert.AreEqual(BioState.Panic, flight.Bio, "label → Bio-FSM");
            Assert.IsTrue(eeg.CanJustifyOverride);

            // even during pilot boost, an EEG basis allows the AI evade boost (L1) + leaves a basis
            cmd = new PilotCommand { boost = true };
            yield return new WaitForFixedUpdate();
            string basis = null;
            flight.AiOverrodePilot += x => basis = x;
            tx.Send(pkt, pkt.Length, "127.0.0.1", BciPort);
            yield return null;
            Assert.IsTrue(flight.RequestAiBoost(Vector3.left, 0.3f));
            StringAssert.StartsWith("EEG:", basis);

            // link lost → CALM after 1 s, basis released
            yield return Until(() => !eeg.Online, 2f);
            Assert.IsFalse(eeg.Online);
            Assert.AreEqual(BioState.Calm, flight.Bio);
            Assert.IsFalse(eeg.OverrideEligible);
        }

        [UnityTest]
        public IEnumerator Eeg_Uncalibrated_IsIgnoredForBioAndOverride()
        {
            var ship = Ship(ai: true, go => go.AddComponent<BCIStateReceiver>().receive = false);
            var eeg = ship.GetComponent<BCIStateReceiver>();
            for (int i = 0; i < 3; i++)
            {
                eeg.Feed(EegJson(false, 0.9f, true, "PANIC"));
                yield return null;
            }
            Assert.IsTrue(eeg.Online);
            Assert.AreEqual(BioState.Calm, ship.GetComponent<ShipFlight>().Bio, "Bio-FSM unchanged before calibration");
            Assert.IsFalse(eeg.CanJustifyOverride, "not used as a basis either");
        }

        [UnityTest]
        public IEnumerator NilLink_SchemaThenCommand_NamesSlotsAndChoices()
        {
            using var server = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { Blocking = false };
            server.Bind(new IPEndPoint(IPAddress.Loopback, NilPort));
            var go = new GameObject("Nil");
            go.SetActive(false);
            var link = go.AddComponent<NilLink>();
            link.serverPort = NilPort;
            link.questionSets = new[] { "tactical" };
            go.SetActive(true);
            spawned.Add(go);

            var buf = new byte[4096];
            EndPoint client = new IPEndPoint(IPAddress.Any, 0);
            NilCommand got = null;
            link.CommandReceived += c => got = c;
            bool commandSent = false;
            float end = Time.realtimeSinceStartup + 3f;
            while (got == null && Time.realtimeSinceStartup < end)
            {
                while (server.Available > 0)
                {
                    int n = server.ReceiveFrom(buf, ref client);
                    var req = MiniJson.ParseObject(Encoding.UTF8.GetString(buf, 0, n));
                    byte[] reply;
                    if (req.Str("cmd") == "schema")
                        reply = Encoding.UTF8.GetBytes("{\"set\":\"tactical\",\"slots\":[\"evade_now.prob\",\"time_left.value\",\"maneuver.index\"]," +
                                                       "\"questions\":{\"maneuver\":{\"type\":\"choice\",\"criteria\":{\"hold\":\"…\",\"break\":\"…\"}}}}");
                    else
                    {
                        var p = new List<byte>();
                        p.AddRange(Encoding.ASCII.GetBytes("ODR1"));
                        p.AddRange(System.BitConverter.GetBytes((uint)req.Num("id")));
                        p.Add(0); p.Add(0);
                        p.AddRange(System.BitConverter.GetBytes((ushort)3));
                        p.AddRange(System.BitConverter.GetBytes(4.5f));
                        foreach (var f in new[] { 0.8f, 0.3f, 1f }) p.AddRange(System.BitConverter.GetBytes(f));
                        reply = p.ToArray();
                    }
                    server.SendTo(reply, client);
                }
                if (link.Online && !commandSent)
                {
                    commandSent = link.SendCommand("Missile inbound from 3 o'clock", null, "tactical") != 0;
                }
                yield return null;
            }
            Assert.IsTrue(link.HasSet("tactical"), "schema received → online");
            Assert.IsNotNull(got, "response received");
            Assert.AreEqual(0.8f, got.Value("evade_now.prob"), 1e-5f);
            Assert.AreEqual("break", got.Choice("maneuver"), "choice index → option name (in the server's order)");
            Assert.AreEqual(4.5f, got.serverMs, 1e-5f);
        }

        /// <summary>
        /// Full L4 flow: enemy missile approaching head-on · no pilot input → unresponsive after 1.5 s → hard evade armed →
        /// sideways boost right before impact. On = evades (hull 100), off = hit (75) — same result as measured in the Godot version.
        /// </summary>
        [UnityTest]
        public IEnumerator PilotFreeze_L4_EvadesMissile_OnlyWhenEnabled([Values(true, false)] bool l4)
        {
            var ship = Ship(ai: true, go => go.GetComponent<OverrideLayers>().pilotFreeze = l4);
            var hull = ship.GetComponent<PlayerHull>();
            var advisor = ship.GetComponent<ThreatAdvisor>();
            advisor.rescueTti = 0f;   // test L4 alone (the predicted-hit last-ditch rescue is in BciRescueTests)
            BreakInfo br = null;
            advisor.BreakExecuted += b => br = b;
            var m = HomingMissile.Launch(MissileSpec.Enemy(), Faction.Enemy, new Vector3(0f, 0f, 300f),
                Quaternion.LookRotation(Vector3.back), ship.GetComponent<Targetable>(), Vector3.zero);
            yield return Until(() => m == null || hull.Hull < hull.maxHull, 10f);
            if (l4)
            {
                Assert.IsNotNull(br, "hard evade executed");
                Assert.IsTrue(br.executed);
                Assert.AreEqual("pilot_freeze", br.armedBy);
                Assert.AreEqual(hull.maxHull, hull.Hull, "evasion succeeded");
            }
            else
            {
                Assert.IsNull(br, "L4 off + no NIL → no intervention");
                Assert.AreEqual(hull.maxHull - 25f, hull.Hull, 0.01f, "hit");
            }
        }

        [Test]
        public void EscapeDirection_CruiseUsesOnlyUpDownLeftRight()
        {
            var all = new[] { Vector3.forward, Vector3.back, Vector3.left, Vector3.right, Vector3.up, Vector3.down };
            var cruise = new[] { Vector3.left, Vector3.right, Vector3.up, Vector3.down };
            foreach (var los in all)
            {
                var d = ThreatAdvisor.ChooseEscape(los, cruise: true, allowDown: true, blocked: null);
                CollectionAssert.Contains(cruise, d, $"missile direction {los} → Cruise only up · down · left · right");
            }
            // head-on missile: same choice as before (6 directions) = left
            Assert.AreEqual(Vector3.left, ThreatAdvisor.ChooseEscape(Vector3.forward, cruise: false, allowDown: true, blocked: null));
            // from the side → up (forward/back excluded in Cruise)
            Assert.AreEqual(Vector3.up, ThreatAdvisor.ChooseEscape(Vector3.left, cruise: true, allowDown: true, blocked: null));
            // near the ground, down is excluded; directions blocked by GCAS are excluded
            Assert.AreNotEqual(Vector3.down, ThreatAdvisor.ChooseEscape(Vector3.left, cruise: true, allowDown: false, blocked: d => d == Vector3.up));
            Assert.AreEqual(Vector3.down, ThreatAdvisor.ChooseEscape(Vector3.left, cruise: true, allowDown: true, blocked: d => d == Vector3.up));
        }

        /// <summary>
        /// Cruise evasion per layer: L1 (PANIC auto-evade) = C (multi-stage maneuver) only, L3 = C+B (open ground — notching impossible) — boost only up/down/left/right, evasion succeeds.
        /// (L1 normally has no AI — OpenDecider evasion only during PANIC.)
        /// </summary>
        [UnityTest]
        public IEnumerator Cruise_NilEvasion_LayerPlan_BoostsUpDownLeftRight([Values(true, false)] bool l3)
        {
            FbwModeController modes = null;
            var ship = Ship(ai: true, go =>
            {
                modes = go.AddComponent<FbwModeController>();
                modes.debugCruiseThrottle = 0f;   // nearly stationary (same conditions as the old test)
                modes.SetFlightMode(FlightMode.Cruise);
                modes.SetAssistLayer(l3 ? AssistLayer.L3_ActiveAI : AssistLayer.L1_Minimal);
            });
            var flight = ship.GetComponent<ShipFlight>();
            var hull = ship.GetComponent<PlayerHull>();
            var advisor = ship.GetComponent<ThreatAdvisor>();
            var breaks = new List<BreakInfo>();
            var dirs = new List<Vector3>();
            advisor.BreakExecuted += b => { breaks.Add(b); dirs.Add(flight.AiBoostDirection); };
            float damage = 0f;
            hull.Damaged += (a, _) => damage += a;
            yield return Seconds(0.5f);   // mode blending done
            if (!l3) Assert.IsTrue(modes.SetPanicEvasion(30f), "L1: PANIC auto-evade (set directly instead of via BciLayerLink)");
            var m = HomingMissile.Launch(MissileSpec.Enemy(), Faction.Enemy, new Vector3(0f, 0f, 300f),
                Quaternion.LookRotation(Vector3.back), ship.GetComponent<Targetable>(), Vector3.zero);
            yield return Until(() => m == null || damage > 0f, 10f);
            Assert.Greater(breaks.Count, 0, "evaded (armed via L4 pilot unresponsive)");
            Assert.AreEqual(l3 ? "C+B" : "C", breaks[0].plan);
            StringAssert.Contains("fbw=Cruise", breaks[0].basis);
            var cruise = new[] { Vector3.left, Vector3.right, Vector3.up, Vector3.down };
            foreach (var d in dirs) CollectionAssert.Contains(cruise, d, "Cruise = up/down/left/right boost only");
            Assert.AreEqual(0f, damage, "evasion succeeded");
        }

        [UnityTest]
        public IEnumerator Avoidance_StopsShipBeforeWall()
        {
            var wall = GameObject.CreatePrimitive(PrimitiveType.Cube);
            int wl = LayerMask.NameToLayer(CombatLayers.World);
            if (wl >= 0) wall.layer = wl;
            wall.transform.position = new Vector3(0f, 0f, 90f);
            wall.transform.localScale = new Vector3(200f, 200f, 4f);
            spawned.Add(wall);
            var ship = Ship(ai: true);
            var hull = ship.GetComponent<PlayerHull>();
            cmd = new PilotCommand { surge = 1f };   // the pilot keeps pushing into the wall
            float closest = float.MaxValue;
            float end = Time.time + 8f;
            while (Time.time < end)
            {
                closest = Mathf.Min(closest, 88f - ship.transform.position.z - 2f);
                yield return new WaitForFixedUpdate();
            }
            Assert.Greater(closest, 3f, "must not touch the wall");
            Assert.AreEqual(hull.maxHull, hull.Hull);
        }
    }
}
