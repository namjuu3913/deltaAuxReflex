// TacticalRadioPlayer — plays the Edge's radio voice on a cockpit AudioSource.
//
// * TTS streams (TTS_START -> binary chunks -> TTS_END) start playing after a short pre-buffer,
//   while the rest is still arriving (streaming AudioClip fed by a PCMReaderCallback).
// * Stream payload may be raw PCM16 (rate from TTS_START) or a WAV (header parsed on the fly).
// * A binary frame outside any stream is played as a whole clip (WAV or raw PCM @ defaultPcmSampleRate).
// * Local voice-cue clips: when the Edge does not synthesize tool acks (EDGE_CONFIG
//   remote_tts_acks=false, i.e. USE_REMOTE_TTS=false), the clip mapped to the action's voice_cue
//   plays instead. Lookup falls back by '_' segments: "fbw_extreme_layer2" -> "fbw_extreme" -> "fbw".
// Radio lines never overlap: they play in arrival order.

using System;
using System.Collections.Generic;
using DeltaAux.Network;
using UnityEngine;

namespace DeltaAux.Voice
{
    [RequireComponent(typeof(AudioSource))]
    public class TacticalRadioPlayer : MonoBehaviour
    {
        [Serializable]
        public struct CueClip
        {
            public string voiceCue;
            public AudioClip clip;
        }

        [SerializeField] TacticalEdgeClient edge;

        [Header("Local voice-cue clips (used when the Edge skips TTS for acks)")]
        [SerializeField] List<CueClip> cueClips = new List<CueClip>();
        [Tooltip("Also play local cue clips when the Edge synthesizes acks remotely (you will hear both).")]
        [SerializeField] bool playLocalCuesWhenRemoteAcks = false;

        [Header("Playback")]
        [SerializeField, Range(0f, 0.5f)] float prebufferSeconds = 0.06f;
        [Tooltip("Sample rate for raw PCM binary frames that arrive outside a TTS_START/TTS_END stream.")]
        [SerializeField] int defaultPcmSampleRate = 24000;
        [Tooltip("Adds high/low-pass filters for a narrow-band radio sound.")]
        [SerializeField] bool radioBandpass = false;
        [SerializeField] float maxStreamSeconds = 60f;

        public event Action<string> LineStarted;   // TTS text ("" for clips without text)
        public event Action LineFinished;

        public bool IsPlaying => _current != null;

        AudioSource _source;
        readonly Dictionary<string, AudioClip> _cueMap = new Dictionary<string, AudioClip>();
        readonly Queue<Item> _queue = new Queue<Item>();
        Item _current;
        RadioStream _receiving;
        bool _remoteAcks = true;   // assume the Edge speaks acks until EDGE_CONFIG says otherwise

        sealed class Item
        {
            public AudioClip Clip;          // whole clip, or the streaming clip once started
            public RadioStream Stream;      // null for whole clips
            public bool OwnsClip;           // destroy the clip afterwards
            public string Text = "";
            public bool Started;
            public float DrainedAt = -1f;
        }

        // ------------------------------------------------------------------ lifecycle

        void Reset() => edge = FindFirstObjectByType<TacticalEdgeClient>();

        void Awake()
        {
            _source = GetComponent<AudioSource>();
            _source.playOnAwake = false;
            _source.loop = false;
            _source.spatialBlend = 0f; // cockpit radio: head-locked 2D
            if (radioBandpass)
            {
                // Explicit checks: Unity's fake-null objects defeat the ?? operator.
                if (!TryGetComponent<AudioHighPassFilter>(out var hp)) hp = gameObject.AddComponent<AudioHighPassFilter>();
                hp.cutoffFrequency = 300f;
                if (!TryGetComponent<AudioLowPassFilter>(out var lp)) lp = gameObject.AddComponent<AudioLowPassFilter>();
                lp.cutoffFrequency = 3400f;
            }
            RebuildCueMap();
        }

        void OnValidate() => RebuildCueMap();

        void OnEnable()
        {
            if (edge == null) return;
            edge.MessageReceived += OnMessage;
            edge.BinaryReceived += OnBinary;
            edge.VoiceCue += OnVoiceCue;
            edge.ConnectionChanged += OnConnectionChanged;
        }

        void OnDisable()
        {
            if (edge != null)
            {
                edge.MessageReceived -= OnMessage;
                edge.BinaryReceived -= OnBinary;
                edge.VoiceCue -= OnVoiceCue;
                edge.ConnectionChanged -= OnConnectionChanged;
            }
            StopAll();
        }

        void RebuildCueMap()
        {
            _cueMap.Clear();
            foreach (var c in cueClips)
                if (!string.IsNullOrEmpty(c.voiceCue) && c.clip != null) _cueMap[c.voiceCue] = c.clip;
        }

        // ------------------------------------------------------------------ public API

        /// Stop the current line and drop everything queued.
        public void StopAll()
        {
            _receiving = null;
            if (_current != null) Finish(_current);
            _current = null;
            while (_queue.Count > 0) Finish(_queue.Dequeue());
            if (_source != null) _source.Stop();
        }

        public void PlayClip(AudioClip clip, string text = "") =>
            Enqueue(new Item { Clip = clip, Text = text ?? "" });

        // ------------------------------------------------------------------ edge events

        void OnConnectionChanged(bool connected)
        {
            if (!connected && _receiving != null)
            {
                _receiving.Complete(); // play what arrived, never wait forever
                _receiving = null;
            }
        }

        void OnMessage(string type, Dictionary<string, object> msg)
        {
            switch (type)
            {
                case "EDGE_CONFIG":
                    _remoteAcks = MiniJson.GetBool(msg, "remote_tts_acks") ?? true;
                    Debug.Log($"[Radio] Edge synthesizes acks: {_remoteAcks}");
                    break;
                case "TTS_START":
                {
                    _receiving?.Complete();
                    int rate = MiniJson.GetInt(msg, "sample_rate") ?? defaultPcmSampleRate;
                    int ch = MiniJson.GetInt(msg, "channels") ?? 1;
                    var fmt = MiniJson.GetString(msg, "format") ?? "pcm_s16le";
                    _receiving = new RadioStream(rate, ch, fmt == "wav");
                    Enqueue(new Item { Stream = _receiving, Text = MiniJson.GetString(msg, "text") ?? "" });
                    break;
                }
                case "TTS_END":
                    _receiving?.Complete();
                    _receiving = null;
                    break;
            }
        }

        void OnBinary(byte[] data)
        {
            if (_receiving != null)
            {
                _receiving.Append(data);
                return;
            }
            var clip = WavUtility.ToAudioClipAuto(data, defaultPcmSampleRate, 1, "radio");
            if (clip != null) Enqueue(new Item { Clip = clip, OwnsClip = true });
        }

        void OnVoiceCue(string cue)
        {
            if (_remoteAcks && !playLocalCuesWhenRemoteAcks) return;
            var clip = FindCueClip(cue);
            if (clip != null) PlayClip(clip, cue);
            else if (!_remoteAcks) Debug.Log($"[Radio] no local clip for voice_cue '{cue}'");
        }

        AudioClip FindCueClip(string cue)
        {
            for (var key = cue; !string.IsNullOrEmpty(key);)
            {
                if (_cueMap.TryGetValue(key, out var clip)) return clip;
                int cut = key.LastIndexOf('_');
                key = cut > 0 ? key.Substring(0, cut) : null;
            }
            return null;
        }

        // ------------------------------------------------------------------ playback

        void Enqueue(Item item) => _queue.Enqueue(item);

        void Update()
        {
            if (_current != null && IsDone(_current))
            {
                Finish(_current);
                _current = null;
            }
            if (_current == null && _queue.Count > 0) _current = _queue.Dequeue();
            if (_current != null && !_current.Started) TryStart(_current);
        }

        void TryStart(Item it)
        {
            if (it.Stream != null)
            {
                var s = it.Stream;
                if (s.Failed) { it.Started = true; return; }  // IsDone() finishes it
                if (!s.FormatKnown || (!s.IsComplete && s.BufferedSeconds < prebufferSeconds)) return;
                if (s.IsComplete && s.BufferedSeconds <= 0f) { it.Started = true; return; }
                int frames = Mathf.Max(1, Mathf.CeilToInt(maxStreamSeconds * s.SampleRate));
                it.Clip = AudioClip.Create("tts", frames, s.Channels, s.SampleRate, true, s.Read);
                it.OwnsClip = true;
            }
            if (it.Clip == null) { it.Started = true; return; }
            _source.clip = it.Clip;
            _source.Play();
            it.Started = true;
            LineStarted?.Invoke(it.Text);
        }

        bool IsDone(Item it)
        {
            if (!it.Started) return false;
            if (it.Stream == null) return it.Clip == null || !_source.isPlaying;
            if (it.Stream.Failed || it.Clip == null) return true;
            if (!it.Stream.IsComplete || !it.Stream.Drained) return false;
            // The reader has handed the last samples to the mixer; let its buffer play out.
            if (it.DrainedAt < 0f) it.DrainedAt = Time.unscaledTime;
            return Time.unscaledTime - it.DrainedAt > 0.2f;
        }

        void Finish(Item it)
        {
            if (it.Started && it.Clip != null && _source.clip == it.Clip)
            {
                _source.Stop();
                _source.clip = null;
                LineFinished?.Invoke();
            }
            if (it.OwnsClip && it.Clip != null) Destroy(it.Clip);
        }
    }

    /// Thread-safe sample FIFO between the WebSocket (main thread) and the audio thread reader.
    sealed class RadioStream
    {
        readonly object _lock = new object();
        readonly bool _isWav;
        readonly List<byte> _header = new List<byte>();
        float[] _buf = new float[24000];
        int _read, _write;              // floats
        byte _carry;                    // dangling byte of a sample split across frames
        bool _hasCarry;
        bool _complete;
        int _bits = 16;
        bool _float;

        public int SampleRate { get; private set; }
        public int Channels { get; private set; }
        public bool FormatKnown { get; private set; }
        public bool Failed { get; private set; }

        public RadioStream(int sampleRate, int channels, bool isWav)
        {
            SampleRate = Mathf.Max(1, sampleRate);
            Channels = Mathf.Max(1, channels);
            _isWav = isWav;
            FormatKnown = !isWav;
        }

        public bool IsComplete { get { lock (_lock) return _complete; } }
        public bool Drained { get { lock (_lock) return _read >= _write; } }
        public float BufferedSeconds { get { lock (_lock) return (_write - _read) / (float)(SampleRate * Channels); } }

        public void Complete() { lock (_lock) _complete = true; }

        public void Append(byte[] data)
        {
            int offset = 0, count = data.Length;
            if (!FormatKnown)
            {
                _header.AddRange(data);
                var hdr = _header.ToArray();
                if (!WavUtility.TryParseHeader(hdr, hdr.Length, out var info))
                {
                    if (_header.Count > 4096) { Failed = true; Debug.LogWarning("[Radio] TTS stream: bad WAV header"); }
                    return;
                }
                SampleRate = info.SampleRate;
                Channels = info.Channels;
                _bits = info.BitsPerSample;
                _float = info.IsFloat;
                FormatKnown = true;
                data = hdr;
                offset = info.DataOffset;
                count = hdr.Length - offset;
                _header.Clear();
            }
            AppendSamples(data, offset, count);
        }

        void AppendSamples(byte[] data, int offset, int count)
        {
            int bps = _bits / 8;
            byte[] src = data;
            if (_hasCarry && bps == 2 && count > 0)
            {
                src = new byte[count + 1];
                src[0] = _carry;
                Buffer.BlockCopy(data, offset, src, 1, count);
                offset = 0;
                count += 1;
                _hasCarry = false;
            }
            int whole = count - count % bps;
            if (bps == 2 && whole < count)
            {
                _carry = src[offset + whole];
                _hasCarry = true;
            }
            int n = whole / bps;
            if (n == 0) return;
            lock (_lock)
            {
                if (_write + n > _buf.Length)
                {
                    int live = _write - _read;
                    var bigger = new float[Mathf.Max(_buf.Length * 2, live + n)];
                    Array.Copy(_buf, _read, bigger, 0, live);
                    _buf = bigger;
                    _write = live;
                    _read = 0;
                }
                WavUtility.ToFloats(src, offset, whole, _bits, _float, _buf, _write);
                _write += n;
            }
        }

        /// PCMReaderCallback (audio thread): fill with buffered samples, silence on underrun.
        public void Read(float[] data)
        {
            lock (_lock)
            {
                int n = Mathf.Min(data.Length, _write - _read);
                if (n > 0) Array.Copy(_buf, _read, data, 0, n);
                for (int i = Mathf.Max(n, 0); i < data.Length; i++) data[i] = 0f;
                if (n > 0) _read += n;
                if (_read == _write) { _read = 0; _write = 0; }  // compact when empty
            }
        }
    }
}
