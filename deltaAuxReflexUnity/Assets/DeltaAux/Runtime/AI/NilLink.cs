using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace DeltaAux.AI
{
    /// <summary>One NIL response.</summary>
    public sealed class NilCommand
    {
        public uint id;
        public string set;
        public string text;
        public float rttMs, serverMs;
        /// <summary>Slot name → value ("maneuver.index", "evade_now.prob", …)</summary>
        public Dictionary<string, float> values = new Dictionary<string, float>();
        /// <summary>choice question → option name ("maneuver" → "evade_left")</summary>
        public Dictionary<string, string> choices = new Dictionary<string, string>();

        public float Value(string key, float def = 0f) => values.TryGetValue(key, out var v) ? v : def;
        public string Choice(string key, string def = "") => choices.TryGetValue(key, out var v) ? v : def;
    }

    /// <summary>
    /// NIL (OpenDecider flight command server) UDP link — pairs with OpenDecider/flight_server/server.py (Godot nil/nil_link.gd).
    /// Communication only: sends natural language and announces the returned number array with slot names attached. Interpretation is up to the receiver (ThreatAdvisor etc.).
    ///
    /// Protocol (little-endian)
    ///   request   UTF-8 JSON {"id", "text", "set"?, "state"?} / {"cmd":"schema", "set"?}
    ///   response  "ODR1", id u32, status u8, reserved u8, n u16, server_ms f32  + n × f32
    ///             schema response is JSON {"set", "slots":[…], "questions":{…}}
    /// Latency · ordering: responses later than staleMs (per-set setStale) and responses arriving after a newer request's response are dropped.
    /// Before the schema arrives, or after 2 consecutive missed responses, the link is offline → schema re-requested every reconnectInterval.
    /// </summary>
    public sealed class NilLink : MonoBehaviour
    {
        [Tooltip("Decision (OpenDecider) server. Left at 127.0.0.1:4300, DECISION_BASE_URL in .env replaces it")]
        public string serverHost = DefaultHost;
        public int serverPort = DefaultPort;
        [Tooltip("Responses arriving later than this (ms) are dropped (for sets not in setStale)")]
        public float staleMs = 300f;

        [Serializable]
        public struct SetStale
        {
            public string set;
            public float ms;
        }

        [Tooltip("Per-set stale threshold (ms). priority sends one request per visible enemy at once and the server processes them one by one " +
                 "(opendecider-small FP8 ≈ 55 ms/enemy), so it matches TargetPriority.timeout (0.8 s)")]
        public SetStale[] setStale = { new SetStale { set = "priority", ms = 800f } };

        public float StaleMsFor(string set)
        {
            if (setStale != null)
                foreach (var s in setStale)
                    if (s.set == set) return s.ms;
            return staleMs;
        }
        [Tooltip("Schema re-request interval while offline (s)")]
        public float reconnectInterval = 2f;
        [Tooltip("Sets to request schemas for. NIL handles only tactical (missile evasion decisions) — natural-language commands · enemy priority belong to the LLM. " +
                 "pilot · priority can be added if the server runs with --all-sets")]
        public string[] questionSets = { "tactical" };

        public event Action<NilCommand> CommandReceived;
        public event Action<uint, string> CommandFailed;
        public event Action<bool> StatusChanged;
        public event Action<uint, string> CommandSent;

        public bool Online { get; private set; }
        public float LastRttMs { get; private set; }

        sealed class Schema
        {
            public List<string> slots = new List<string>();
            public Dictionary<string, List<string>> choices = new Dictionary<string, List<string>>();
        }

        sealed class Pending
        {
            public long ticks;
            public string text, set;
        }

        readonly Dictionary<string, Schema> schemas = new Dictionary<string, Schema>();
        readonly Dictionary<uint, Pending> pending = new Dictionary<uint, Pending>();
        readonly Dictionary<string, uint> newestDone = new Dictionary<string, uint>();
        readonly Stopwatch clock = Stopwatch.StartNew();
        UdpEndpoint udp;
        uint nextId = 1;
        float retryLeft;
        int misses;

        /// <summary>Built-in defaults. .env only replaces fields still at these values, so a host/port
        /// set in the Inspector (or by a test) is never overwritten.</summary>
        public const string DefaultHost = "127.0.0.1";
        public const int DefaultPort = 4300;

        /// <summary>False when ENABLE_DECISION=false: the link stays offline and nothing is sent.</summary>
        public bool DecisionEnabled { get; private set; } = true;

        void ApplyEnv()
        {
            DecisionEnabled = DotEnv.Bool("ENABLE_DECISION", true);
            // DECISION_BASE_URL=udp://host:port (OpenDecider flight_server UDP protocol)
            if (serverHost == DefaultHost && serverPort == DefaultPort &&
                DotEnv.TryHostPort(DotEnv.Get("DECISION_BASE_URL"), out var host, out var port))
            {
                serverHost = host;
                serverPort = port;
            }
        }

        void OnEnable()
        {
            ApplyEnv();
            if (!DecisionEnabled)
            {
                Debug.Log("[NilLink] ENABLE_DECISION=false — decision server skipped (NIL stays offline)");
                return;
            }
            udp = UdpEndpoint.Connect(serverHost, serverPort);
            UdpEndpoint.Warn("NilLink", $"connect {serverHost}:{serverPort}", udp);
            RequestSchema();
        }

        void OnDisable()
        {
            udp?.Dispose();
            udp = null;
            SetOnline(false);
        }

        public bool HasSet(string set) => Online && schemas.ContainsKey(set);

        /// <summary>Sends a natural-language command. Returns the request id (0 if offline).</summary>
        public uint SendCommand(string text, Dictionary<string, object> state = null, string set = "pilot")
        {
            text = text?.Trim();
            if (string.IsNullOrEmpty(text)) return 0;
            if (!Online)
            {
                CommandFailed?.Invoke(0, "offline");
                return 0;
            }
            uint id = nextId;
            nextId = nextId % 0x7FFFFFFF + 1;
            var req = new Dictionary<string, object> { ["id"] = id, ["text"] = text };
            if (set != "pilot") req["set"] = set;
            if (state != null && state.Count > 0) req["state"] = state;
            udp.Send(Encoding.UTF8.GetBytes(MiniJson.Serialize(req)));
            pending[id] = new Pending { ticks = clock.ElapsedTicks, text = text, set = set };
            if (set == "pilot") CommandSent?.Invoke(id, text);
            return id;
        }

        void RequestSchema()
        {
            if (udp == null) return;
            foreach (var set in questionSets)
            {
                var req = new Dictionary<string, object> { ["cmd"] = "schema" };
                if (set != "pilot") req["set"] = set;
                udp.Send(Encoding.UTF8.GetBytes(MiniJson.Serialize(req)));
            }
            retryLeft = reconnectInterval;
        }

        void Update()
        {
            if (udp == null) return;
            foreach (var pkt in udp.Poll())
            {
                if (pkt.Length >= 16 && pkt[0] == 'O' && pkt[1] == 'D' && pkt[2] == 'R' && pkt[3] == '1') OnNumbers(pkt);
                else OnJson(Encoding.UTF8.GetString(pkt));
            }

            // clean up requests with no response (timeout)
            var expired = new List<uint>();
            foreach (var kv in pending)
                if (MsSince(kv.Value.ticks) > StaleMsFor(kv.Value.set) * 3f) expired.Add(kv.Key);
            foreach (var id in expired)
            {
                pending.Remove(id);
                misses++;
                CommandFailed?.Invoke(id, "timeout");
            }
            if (Online && misses >= 2) SetOnline(false);

            if (!Online)
            {
                retryLeft -= Time.unscaledDeltaTime;
                if (retryLeft <= 0f) RequestSchema();
            }
        }

        float MsSince(long ticks) => (float)((clock.ElapsedTicks - ticks) * 1000.0 / Stopwatch.Frequency);

        void OnJson(string text)
        {
            var d = MiniJson.ParseObject(text);
            var slots = d.Arr("slots");
            if (slots == null) return;
            string set = d.Str("set", "pilot");   // older servers have no set → pilot
            var sch = new Schema();
            foreach (var s in slots) sch.slots.Add(Convert.ToString(s));
            var qs = d.Obj("questions");
            if (qs != null)
                foreach (var kv in qs)
                {
                    var q = kv.Value as Dictionary<string, object>;
                    if (q.Str("type") != "choice") continue;
                    var opts = new List<string>();
                    if (q.TryGetValue("criteria", out var crit))
                    {
                        if (crit is Dictionary<string, object> cd) opts.AddRange(cd.Keys);   // order sent by the server = index
                        else if (crit is List<object> cl) foreach (var o in cl) opts.Add(Convert.ToString(o));
                    }
                    sch.choices[kv.Key] = opts;
                }
            schemas[set] = sch;
            misses = 0;
            SetOnline(true);
        }

        void OnNumbers(byte[] p)
        {
            uint id = BitConverter.ToUInt32(p, 4);
            byte status = p[8];
            int n = BitConverter.ToUInt16(p, 10);
            float serverMs = BitConverter.ToSingle(p, 12);
            if (!pending.TryGetValue(id, out var sent)) return;   // already timed out / unknown request
            pending.Remove(id);
            misses = 0;
            float rtt = MsSince(sent.ticks);
            LastRttMs = rtt;
            if (status != 0) { CommandFailed?.Invoke(id, $"server status {status}"); return; }
            if (rtt > StaleMsFor(sent.set)) { CommandFailed?.Invoke(id, $"stale ({rtt:0} ms)"); return; }
            newestDone.TryGetValue(sent.set, out uint newest);
            if (id < newest) { CommandFailed?.Invoke(id, "superseded"); return; }
            newestDone[sent.set] = id;
            if (p.Length < 16 + n * 4) { CommandFailed?.Invoke(id, "short packet"); return; }

            schemas.TryGetValue(sent.set, out var sch);
            var cmd = new NilCommand { id = id, set = sent.set, text = sent.text, rttMs = rtt, serverMs = serverMs };
            for (int i = 0; i < n; i++)
            {
                string key = sch != null && i < sch.slots.Count ? sch.slots[i] : $"slot{i}";
                cmd.values[key] = BitConverter.ToSingle(p, 16 + i * 4);
            }
            if (sch != null)
                foreach (var kv in sch.choices)
                    if (cmd.values.TryGetValue(kv.Key + ".index", out float idx))
                    {
                        int k = Mathf.RoundToInt(idx);
                        if (k >= 0 && k < kv.Value.Count) cmd.choices[kv.Key] = kv.Value[k];
                    }
            CommandReceived?.Invoke(cmd);
        }

        void SetOnline(bool v)
        {
            if (v == Online) return;
            Online = v;
            if (!v) retryLeft = 0f;
            StatusChanged?.Invoke(v);
            Debug.Log($"[NilLink] {(v ? "online" : "offline")} ({serverHost}:{serverPort})");
        }
    }
}
