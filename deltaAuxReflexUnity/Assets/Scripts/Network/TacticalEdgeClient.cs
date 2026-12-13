// TacticalEdgeClient — WebSocket link to the Edge bridge (edge_bridge/bridge.py now,
// Rust EdgeServer later). Receives TACTICAL_ACTION commands and dispatches them on the Unity
// main thread; carries PTT audio up and TTS radio audio down as binary frames.
//
// Protocol:
//   Unity -> Edge : {"type":"TELEMETRY","gaze_target":"SAM_02","bci_state":"NORMAL"}
//                   {"type":"AUDIO_START","sample_rate":16000,"channels":1,"format":"pcm_s16le"}
//                   <binary PCM16 chunks>  {"type":"AUDIO_END"} | {"type":"AUDIO_CANCEL"}
//   Edge -> Unity : {"type":"EDGE_CONFIG","remote_tts_acks":true}
//                   {"type":"TACTICAL_ACTION","action":"<tool>","params":{...},"voice_cue":"<cue>"}
//                   {"type":"TTS_START","id":1,"sample_rate":24000,"channels":1,"format":"pcm_s16le"|"wav","text":"..."}
//                   <binary audio chunks>  {"type":"TTS_END","id":1}
//
// No external packages: System.Net.WebSockets + UnityEngine only. A minimal JSON
// reader lives at the bottom because JsonUtility cannot express params whose
// "layer" is a string in one tool and an int in another.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace DeltaAux.Network
{
    public class TacticalEdgeClient : MonoBehaviour
    {
        [Header("Connection")]
        [Tooltip("Edge bridge WebSocket. Left at the default, EDGE_WS_URL in .env replaces it")]
        [SerializeField] string serverUri = DefaultServerUri;
        [SerializeField] float reconnectDelaySeconds = 3f;

        [Header("Telemetry (sent when changed)")]
        [SerializeField] bool sendTelemetry = true;
        [SerializeField] string gazeTarget = "";
        [SerializeField] string bciState = "NORMAL";

        [Header("Game wiring")]
        [Tooltip("Add a TacticalActionRouter (missile / CIWS / FBW / map) to this object if it has none")]
        [SerializeField] bool autoAddRouter = true;

        [Header("Debug")]
        [SerializeField] bool logRawMessages = false;

        // Subscribe from gameplay systems; the virtual handlers below invoke these.
        public event Action<string, bool> SetTacticalMapLayer;   // layer, enabled
        public event Action<string, int?> ConfigureFBW;          // mode (null = unchanged), layer (null = unchanged)
        public event Action<bool, string> ToggleCIWS;            // active, priority
        public event Action<string> LaunchMissile;               // targetType
        public event Action<string> VoiceCue;                    // cue key, for audio

        // Non-action traffic (EDGE_CONFIG, TTS_START, TTS_END, ...) and binary frames (TTS audio),
        // in wire order, on the main thread. Used by TacticalRadioPlayer.
        public event Action<string, Dictionary<string, object>> MessageReceived;  // type, message
        public event Action<byte[]> BinaryReceived;
        public event Action<bool> ConnectionChanged;

        public bool IsConnected => _connected;

        /// Id of the TACTICAL_ACTION being dispatched (valid only inside an action handler / event).
        public int? CurrentActionId { get; private set; }
        public string CurrentAction { get; private set; }
        bool? _currentResult;
        public string GazeTarget { get => gazeTarget; set => gazeTarget = value ?? ""; }
        public string BciState { get => bciState; set => bciState = value ?? ""; }

        struct Frame
        {
            public string Text;   // text frame when non-null
            public byte[] Data;   // binary frame otherwise
        }

        readonly ConcurrentQueue<Frame> _inbound = new ConcurrentQueue<Frame>();
        readonly ConcurrentQueue<Frame> _outbound = new ConcurrentQueue<Frame>();
        readonly ConcurrentQueue<string> _logs = new ConcurrentQueue<string>();
        readonly SemaphoreSlim _sendSignal = new SemaphoreSlim(0);

        CancellationTokenSource _cts;
        Task _loop;
        volatile ClientWebSocket _ws;   // current socket, for a clean close on disable
        volatile bool _connected;
        bool _wasConnected;
        string _lastSentTelemetry;

        // ------------------------------------------------------------------ lifecycle

        void Awake()
        {
            if (autoAddRouter && GetComponent<TacticalActionRouter>() == null)
                gameObject.AddComponent<TacticalActionRouter>();
        }

        public const string DefaultServerUri = "ws://127.0.0.1:8765";

        void OnEnable()
        {
            // EDGE_WS_URL in .env replaces the default only (an Inspector value always wins).
            if (serverUri == DefaultServerUri)
                serverUri = DeltaAux.AI.DotEnv.Get("EDGE_WS_URL", DefaultServerUri);
            _cts = new CancellationTokenSource();
            var uri = new Uri(serverUri);
            var delay = TimeSpan.FromSeconds(Mathf.Max(0.1f, reconnectDelaySeconds));
            _loop = Task.Run(() => ConnectionLoop(uri, delay, _cts.Token));
        }

        void OnDisable()
        {
            // Say goodbye first: cancelling a pending ReceiveAsync aborts the socket without a close frame,
            // which the Edge logs as a connection error.
            var ws = _ws;
            if (ws != null && ws.State == WebSocketState.Open)
            {
                try { ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "client disabled", CancellationToken.None).Wait(300); }
                catch (Exception) { }
            }
            _cts?.Cancel();
            try { _loop?.Wait(1000); } catch (AggregateException) { }
            _cts?.Dispose();
            _cts = null;
            _loop = null;
            _connected = false;
        }

        void Update()
        {
            while (_logs.TryDequeue(out var log)) Debug.Log(log);

            if (_connected != _wasConnected)
            {
                _wasConnected = _connected;
                _lastSentTelemetry = null; // resend telemetry on (re)connect
                ConnectionChanged?.Invoke(_wasConnected);
            }

            while (_inbound.TryDequeue(out var frame))
            {
                if (frame.Text != null) HandleMessage(frame.Text);
                else SafeInvoke(BinaryReceived, frame.Data);
            }

            if (sendTelemetry && _connected) PushTelemetryIfChanged();
        }

        // ------------------------------------------------------------------ outbound

        /// Update telemetry; it is sent on the next frame if it changed (and on every reconnect).
        public void SendTelemetry(string gaze, string bci)
        {
            GazeTarget = gaze;
            BciState = bci;
        }

        /// Queue a JSON text frame. Returns false (and drops it) while disconnected.
        public bool SendText(string json)
        {
            if (!_connected || json == null) return false;
            _outbound.Enqueue(new Frame { Text = json });
            _sendSignal.Release();
            return true;
        }

        /// Queue a binary frame (e.g. PTT PCM chunk). Returns false (and drops it) while disconnected.
        public bool SendBinary(byte[] data)
        {
            if (!_connected || data == null || data.Length == 0) return false;
            _outbound.Enqueue(new Frame { Data = data });
            _sendSignal.Release();
            return true;
        }

        void PushTelemetryIfChanged()
        {
            var json = "{\"type\":\"TELEMETRY\",\"gaze_target\":" + MiniJson.Quote(gazeTarget) +
                       ",\"bci_state\":" + MiniJson.Quote(bciState) + "}";
            if (json == _lastSentTelemetry) return;
            _lastSentTelemetry = json;
            SendText(json);
        }

        // ------------------------------------------------------------------ background I/O

        async Task ConnectionLoop(Uri uri, TimeSpan retryDelay, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                using (var ws = new ClientWebSocket())
                {
                    try
                    {
                        await ws.ConnectAsync(uri, ct).ConfigureAwait(false);
                        _ws = ws;
                        while (_outbound.TryDequeue(out _)) { } // drop stale frames
                        _connected = true;
                        _logs.Enqueue($"[TacticalEdge] connected {uri}");

                        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct))
                        {
                            var send = SendLoop(ws, linked.Token);
                            await ReceiveLoop(ws, ct).ConfigureAwait(false);
                            linked.Cancel();
                            try { await send.ConfigureAwait(false); } catch (OperationCanceledException) { }
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                    catch (Exception e)
                    {
                        _logs.Enqueue($"[TacticalEdge] connection failed/lost: {e.GetType().Name}: {e.Message}");
                    }
                    finally
                    {
                        _ws = null;
                        if (_connected) _logs.Enqueue("[TacticalEdge] disconnected");
                        _connected = false;
                        if (ws.State == WebSocketState.Open)
                        {
                            try
                            {
                                using (var t = new CancellationTokenSource(500))
                                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", t.Token).ConfigureAwait(false);
                            }
                            catch { ws.Abort(); }
                        }
                    }
                }

                if (ct.IsCancellationRequested) break;
                try { await Task.Delay(retryDelay, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }

        async Task ReceiveLoop(ClientWebSocket ws, CancellationToken ct)
        {
            var buffer = new ArraySegment<byte>(new byte[16384]);
            using (var ms = new MemoryStream())
            {
                while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    ms.SetLength(0);
                    WebSocketReceiveResult r;
                    do
                    {
                        r = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                        if (r.MessageType == WebSocketMessageType.Close) return;
                        ms.Write(buffer.Array, buffer.Offset, r.Count);
                    } while (!r.EndOfMessage);

                    if (r.MessageType == WebSocketMessageType.Text)
                        _inbound.Enqueue(new Frame { Text = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length) });
                    else
                        _inbound.Enqueue(new Frame { Data = ms.ToArray() });
                }
            }
        }

        async Task SendLoop(ClientWebSocket ws, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                await _sendSignal.WaitAsync(ct).ConfigureAwait(false);
                while (_outbound.TryDequeue(out var f))
                {
                    if (f.Text != null)
                    {
                        var bytes = Encoding.UTF8.GetBytes(f.Text);
                        await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await ws.SendAsync(new ArraySegment<byte>(f.Data), WebSocketMessageType.Binary, true, ct).ConfigureAwait(false);
                    }
                }
            }
        }

        // ------------------------------------------------------------------ dispatch (main thread)

        void HandleMessage(string json)
        {
            if (logRawMessages) Debug.Log($"[TacticalEdge] <- {json}");

            Dictionary<string, object> msg;
            try { msg = MiniJson.Parse(json) as Dictionary<string, object>; }
            catch (Exception e) { Debug.LogWarning($"[TacticalEdge] bad JSON ({e.Message}): {json}"); return; }
            if (msg == null) return;

            var type = MiniJson.GetString(msg, "type");
            if (type != "TACTICAL_ACTION")
            {
                if (MessageReceived != null)
                {
                    try { MessageReceived(type, msg); }
                    catch (Exception e) { Debug.LogException(e); }
                }
                return;
            }

            var action = MiniJson.GetString(msg, "action");
            var p = msg.TryGetValue("params", out var po) ? po as Dictionary<string, object> : null;
            p = p ?? new Dictionary<string, object>();

            CurrentActionId = MiniJson.GetInt(msg, "id");
            CurrentAction = action;
            _currentResult = null;
            try
            {
                switch (action)
                {
                    case "set_tactical_map_layer":
                    {
                        var layer = MiniJson.GetString(p, "layer");
                        var enabled = MiniJson.GetBool(p, "enabled");
                        if (layer == null || enabled == null) { Warn(action, p); return; }
                        OnSetTacticalMapLayer(layer, enabled.Value);
                        break;
                    }
                    case "configure_fbw":
                        OnConfigureFBW(MiniJson.GetString(p, "mode"), MiniJson.GetInt(p, "layer"));
                        break;
                    case "toggle_ciws":
                    {
                        var active = MiniJson.GetBool(p, "active");
                        if (active == null) { Warn(action, p); return; }
                        OnToggleCIWS(active.Value, MiniJson.GetString(p, "priority") ?? "auto");
                        break;
                    }
                    case "launch_missile":
                        OnLaunchMissile(MiniJson.GetString(p, "target_type") ?? "enemy_missile");
                        break;
                    default:
                        Debug.LogWarning($"[TacticalEdge] unknown action '{action}'");
                        return;
                }
            }
            catch (Exception e)
            {
                Debug.LogException(e); // a broken subscriber must not kill the queue drain
            }
            finally
            {
                CurrentActionId = null;
                CurrentAction = null;
            }

            // Local cue only if no handler reported a failure (a failed launch must not sound "fox").
            var cue = MiniJson.GetString(msg, "voice_cue");
            if (_currentResult != false && !string.IsNullOrEmpty(cue)) SafeInvoke(VoiceCue, cue);
        }

        /// Report the outcome of the action being dispatched -> ACTION_RESULT to the Edge, which then
        /// speaks the ack (ok) or a failure line for `reason` (e.g. no_target, empty, reloading).
        /// Call from inside an action handler / event. Actions nobody reports keep the default ack.
        public void ReportActionResult(bool ok, string reason = null, string detail = null)
        {
            if (CurrentAction == null)
            {
                Debug.LogWarning("[TacticalEdge] ReportActionResult called outside an action dispatch");
                return;
            }
            _currentResult = _currentResult == false ? false : ok;   // any failure wins
            var json = "{\"type\":\"ACTION_RESULT\",\"id\":" + (CurrentActionId.HasValue ? CurrentActionId.Value.ToString() : "null") +
                       ",\"action\":" + MiniJson.Quote(CurrentAction) +
                       ",\"ok\":" + (ok ? "true" : "false") +
                       ",\"reason\":" + (reason == null ? "null" : MiniJson.Quote(reason)) +
                       ",\"detail\":" + (detail == null ? "null" : MiniJson.Quote(detail)) + "}";
            SendText(json);
        }

        static void SafeInvoke<T>(Action<T> evt, T arg)
        {
            if (evt == null) return;
            try { evt(arg); }
            catch (Exception e) { Debug.LogException(e); }
        }

        static void Warn(string action, Dictionary<string, object> p) =>
            Debug.LogWarning($"[TacticalEdge] {action}: missing/invalid params ({p.Count} keys)");

        // ------------------------------------------------------------------ handlers (stubs)
        // Override in a subclass or subscribe to the events to wire real systems.

        protected virtual void OnSetTacticalMapLayer(string layer, bool enabled)
        {
            Debug.Log($"[TacticalEdge] set_tactical_map_layer  layer={layer}  enabled={enabled}");
            SetTacticalMapLayer?.Invoke(layer, enabled);
        }

        protected virtual void OnConfigureFBW(string mode, int? layer)
        {
            Debug.Log($"[TacticalEdge] configure_fbw  mode={mode ?? "(unchanged)"}  layer={(layer.HasValue ? layer.Value.ToString() : "(unchanged)")}");
            ConfigureFBW?.Invoke(mode, layer);
        }

        protected virtual void OnToggleCIWS(bool active, string priority)
        {
            Debug.Log($"[TacticalEdge] toggle_ciws  active={active}  priority={priority}");
            ToggleCIWS?.Invoke(active, priority);
        }

        protected virtual void OnLaunchMissile(string targetType)
        {
            Debug.Log($"[TacticalEdge] launch_missile  target_type={targetType}");
            LaunchMissile?.Invoke(targetType);
        }
    }

    /// Minimal JSON reader: object -> Dictionary<string,object>, array -> List<object>,
    /// string, double, bool, null. Enough for the Edge protocol; not a general library.
    public static class MiniJson
    {
        public static object Parse(string s)
        {
            int i = 0;
            var v = ReadValue(s, ref i);
            SkipWs(s, ref i);
            if (i != s.Length) throw new FormatException($"trailing data at {i}");
            return v;
        }

        public static string GetString(Dictionary<string, object> d, string k) =>
            d.TryGetValue(k, out var v) ? v as string : null;

        public static bool? GetBool(Dictionary<string, object> d, string k)
        {
            if (!d.TryGetValue(k, out var v)) return null;
            if (v is bool b) return b;
            if (v is string s && bool.TryParse(s, out var sb)) return sb;
            return null;
        }

        public static int? GetInt(Dictionary<string, object> d, string k)
        {
            if (!d.TryGetValue(k, out var v)) return null;
            if (v is double n) return (int)n;
            if (v is string s && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var si)) return si;
            return null;
        }

        public static string Quote(string s)
        {
            if (s == null) return "null";
            var sb = new StringBuilder(s.Length + 2).Append('"');
            foreach (var c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.Append('"').ToString();
        }

        static void SkipWs(string s, ref int i)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        }

        static object ReadValue(string s, ref int i)
        {
            SkipWs(s, ref i);
            if (i >= s.Length) throw new FormatException("unexpected end");
            char c = s[i];
            if (c == '{') return ReadObject(s, ref i);
            if (c == '[') return ReadArray(s, ref i);
            if (c == '"') return ReadString(s, ref i);
            if (Lit(s, ref i, "true")) return true;
            if (Lit(s, ref i, "false")) return false;
            if (Lit(s, ref i, "null")) return null;
            return ReadNumber(s, ref i);
        }

        static bool Lit(string s, ref int i, string lit)
        {
            if (string.CompareOrdinal(s, i, lit, 0, lit.Length) != 0) return false;
            i += lit.Length;
            return true;
        }

        static Dictionary<string, object> ReadObject(string s, ref int i)
        {
            var d = new Dictionary<string, object>();
            i++; // {
            SkipWs(s, ref i);
            if (i < s.Length && s[i] == '}') { i++; return d; }
            while (true)
            {
                SkipWs(s, ref i);
                if (i >= s.Length || s[i] != '"') throw new FormatException($"expected key at {i}");
                var key = ReadString(s, ref i);
                SkipWs(s, ref i);
                if (i >= s.Length || s[i] != ':') throw new FormatException($"expected ':' at {i}");
                i++;
                d[key] = ReadValue(s, ref i);
                SkipWs(s, ref i);
                if (i >= s.Length) throw new FormatException("unterminated object");
                if (s[i] == ',') { i++; continue; }
                if (s[i] == '}') { i++; return d; }
                throw new FormatException($"expected ',' or '}}' at {i}");
            }
        }

        static List<object> ReadArray(string s, ref int i)
        {
            var list = new List<object>();
            i++; // [
            SkipWs(s, ref i);
            if (i < s.Length && s[i] == ']') { i++; return list; }
            while (true)
            {
                list.Add(ReadValue(s, ref i));
                SkipWs(s, ref i);
                if (i >= s.Length) throw new FormatException("unterminated array");
                if (s[i] == ',') { i++; continue; }
                if (s[i] == ']') { i++; return list; }
                throw new FormatException($"expected ',' or ']' at {i}");
            }
        }

        static string ReadString(string s, ref int i)
        {
            var sb = new StringBuilder();
            i++; // opening quote
            while (i < s.Length)
            {
                char c = s[i++];
                if (c == '"') return sb.ToString();
                if (c != '\\') { sb.Append(c); continue; }
                if (i >= s.Length) break;
                char e = s[i++];
                switch (e)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        if (i + 4 > s.Length) throw new FormatException("bad \\u escape");
                        sb.Append((char)int.Parse(s.Substring(i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                        i += 4;
                        break;
                    default: throw new FormatException($"bad escape \\{e}");
                }
            }
            throw new FormatException("unterminated string");
        }

        static double ReadNumber(string s, ref int i)
        {
            int start = i;
            while (i < s.Length && "+-0123456789.eE".IndexOf(s[i]) >= 0) i++;
            if (start == i) throw new FormatException($"unexpected '{s[i]}' at {i}");
            return double.Parse(s.Substring(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture);
        }
    }
}
