using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace DeltaAux.AI
{
    /// <summary>NIL 응답 하나.</summary>
    public sealed class NilCommand
    {
        public uint id;
        public string set;
        public string text;
        public float rttMs, serverMs;
        /// <summary>슬롯 이름 → 값 ("maneuver.index", "evade_now.prob", …)</summary>
        public Dictionary<string, float> values = new Dictionary<string, float>();
        /// <summary>choice 질문 → 선택지 이름 ("maneuver" → "evade_left")</summary>
        public Dictionary<string, string> choices = new Dictionary<string, string>();

        public float Value(string key, float def = 0f) => values.TryGetValue(key, out var v) ? v : def;
        public string Choice(string key, string def = "") => choices.TryGetValue(key, out var v) ? v : def;
    }

    /// <summary>
    /// NIL(OpenDecider 비행 명령 서버) UDP 링크 — OpenDecider/flight_server/server.py 와 짝 (Godot nil/nil_link.gd).
    /// 역할은 통신만: 자연어를 보내고, 돌아온 숫자 배열에 슬롯 이름을 붙여 알림. 해석은 받는 쪽(ThreatAdvisor 등)이 한다.
    ///
    /// 프로토콜 (리틀 엔디안)
    ///   요청  UTF-8 JSON {"id", "text", "set"?, "state"?} / {"cmd":"schema", "set"?}
    ///   응답  "ODR1", id u32, status u8, reserved u8, n u16, server_ms f32  + n × f32
    ///         스키마 응답은 JSON {"set", "slots":[…], "questions":{…}}
    /// 지연 · 순서: staleMs(세트별 setStale)보다 늦은 응답, 더 새 요청의 응답을 받은 뒤 도착한 응답은 버림.
    /// 스키마를 받기 전이거나 응답이 연속 2번 끊기면 offline → reconnectInterval마다 스키마 재요청.
    /// </summary>
    public sealed class NilLink : MonoBehaviour
    {
        [Tooltip("Decision (OpenDecider) server. Left at 127.0.0.1:4300, DECISION_BASE_URL in .env replaces it")]
        public string serverHost = DefaultHost;
        public int serverPort = DefaultPort;
        [Tooltip("이 시간(ms)보다 늦게 도착한 응답은 버림 (setStale에 없는 세트)")]
        public float staleMs = 300f;

        [Serializable]
        public struct SetStale
        {
            public string set;
            public float ms;
        }

        [Tooltip("세트별 stale 기준 (ms). priority는 보이는 적마다 요청을 한꺼번에 보내고 서버는 하나씩 처리하므로 " +
                 "(opendecider-small FP8 ≈ 55 ms/적) TargetPriority.timeout(0.8 s)과 맞춤")]
        public SetStale[] setStale = { new SetStale { set = "priority", ms = 800f } };

        public float StaleMsFor(string set)
        {
            if (setStale != null)
                foreach (var s in setStale)
                    if (s.set == set) return s.ms;
            return staleMs;
        }
        [Tooltip("offline일 때 스키마 재요청 간격 (s)")]
        public float reconnectInterval = 2f;
        [Tooltip("스키마를 요청할 세트. NIL은 tactical(미사일 회피 판단)만 — 자연어 명령 · 적 우선순위는 LLM 담당. " +
                 "서버를 --all-sets로 띄우면 pilot · priority도 넣을 수 있음")]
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
            UdpEndpoint.Warn("NilLink", $"{serverHost}:{serverPort} 연결", udp);
            RequestSchema();
        }

        void OnDisable()
        {
            udp?.Dispose();
            udp = null;
            SetOnline(false);
        }

        public bool HasSet(string set) => Online && schemas.ContainsKey(set);

        /// <summary>자연어 명령 전송. 반환: 요청 id (offline이면 0).</summary>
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

            // 응답이 안 온 요청 정리 (타임아웃)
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
            string set = d.Str("set", "pilot");   // 예전 서버는 set 없음 → pilot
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
                        if (crit is Dictionary<string, object> cd) opts.AddRange(cd.Keys);   // 서버가 보낸 순서 = index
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
            if (!pending.TryGetValue(id, out var sent)) return;   // 이미 타임아웃 처리 / 모르는 요청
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
