// VoiceCommandInput — Push-to-talk microphone capture streamed to the Edge bridge.
//
// While PTT is held: 16 kHz mono PCM16 chunks are sent every frame as binary WebSocket frames,
// framed by AUDIO_START / AUDIO_END (AUDIO_CANCEL when shorter than minRecordSeconds).
//
// PTT binding is never hard-coded. Any of these can drive it:
//   * pttAction    — InputActionProperty: pick an action from an .inputactions asset (Use Reference)
//                    or bind inline in the Inspector (VR controller button, HOTAS button, key, ...).
//   * fallbackKey  — a KeyCode (works with the Input System-only player setting).
//   * StartRecording() / StopRecordingAndSend() — call from your own input manager.

using System;
using DeltaAux.Network;
using UnityEngine;
#if ENABLE_INPUT_SYSTEM
using DeltaAux.Input;
using UnityEngine.InputSystem;
#endif

namespace DeltaAux.Voice
{
    public class VoiceCommandInput : MonoBehaviour
    {
        public const int TargetSampleRate = 16000;

        [Header("Edge link")]
        [SerializeField] TacticalEdgeClient edge;

        [Header("PTT binding")]
        [Tooltip("Also read the project's \"VoicePtt\" action: keybindings.json (keyboard / VR) and the HOSAS map " +
                 "(F1 menu click-rebind, hand-aware L/R stick buttons). Recommended for the T.16000M Duo.")]
        public bool useProjectKeyBindings = true;
#if ENABLE_INPUT_SYSTEM
        [Tooltip("Held = transmit. Use Reference to pick an action from an .inputactions asset, or bind inline.")]
        public InputActionProperty pttAction;
#endif
        [Tooltip("Optional keyboard/mouse fallback. None = disabled.")]
        public KeyCode fallbackKey = KeyCode.None;

        [Header("Microphone")]
        [Tooltip("Empty = system default device. See Microphone.devices for names.")]
        [SerializeField] string microphoneDevice = "";
        [Tooltip("Keep the mic running between transmissions: no start-up delay and the pre-roll works.")]
        [SerializeField] bool keepMicrophoneOpen = true;
        [Tooltip("Audio captured before PTT press, so the first syllable is not clipped.")]
        [SerializeField, Range(0f, 0.5f)] float preRollSeconds = 0.15f;
        [SerializeField] float maxRecordSeconds = 15f;
        [Tooltip("Shorter transmissions are cancelled (accidental taps).")]
        [SerializeField] float minRecordSeconds = 0.25f;

        public event Action RecordingStarted;
        public event Action<float, bool> RecordingStopped;  // seconds, sent (false = cancelled)

        public bool IsRecording { get; private set; }
        public float CurrentLevel { get; private set; }     // peak 0..1 of the last chunk, for a HUD meter
        public string ActiveDevice => _device ?? "(default)";

        AudioClip _micClip;
        string _device;
        int _micRate;
        float _micOpenedAt;
        int _readPos;
        int _samplesSent;
        float _recordStartedAt;
        bool _prevPressed;
        LinearResampler _resampler;
        short[] _outBuf = new short[0];
#if ENABLE_INPUT_SYSTEM
        bool _weEnabledAction;
        InputAction _projectXrPtt;   // VR buttons from keybindings.json "xr"
#endif
#if ENABLE_INPUT_SYSTEM && !ENABLE_LEGACY_INPUT_MANAGER
        Key _fallbackInputKey = Key.None;
        int _fallbackMouseButton = -1;
        KeyCode _mappedKeyCode = KeyCode.None;
#endif

        // ------------------------------------------------------------------ lifecycle

        void Reset() => edge = FindFirstObjectByType<TacticalEdgeClient>();

        void OnEnable()
        {
#if ENABLE_INPUT_SYSTEM
            var a = pttAction.action;
            if (a != null && !a.enabled)
            {
                a.Enable();
                _weEnabledAction = true;
            }
            if (useProjectKeyBindings)
            {
                _projectXrPtt = new InputAction("VoicePttXr", InputActionType.Button);
                foreach (var p in KeyBindings.XrPaths(KeyBindings.VoicePtt)) _projectXrPtt.AddBinding(p);
                _projectXrPtt.Enable();
            }
#endif
            if (keepMicrophoneOpen) OpenMicrophone();
        }

        void OnDisable()
        {
            if (IsRecording) StopRecordingAndSend();
#if ENABLE_INPUT_SYSTEM
            if (_weEnabledAction) pttAction.action?.Disable();
            _weEnabledAction = false;
            _projectXrPtt?.Dispose();
            _projectXrPtt = null;
#endif
            CloseMicrophone();
            _prevPressed = false;
        }

        void Update()
        {
            bool pressed = IsPttPressed();
            if (pressed && !_prevPressed) StartRecording();
            else if (!pressed && _prevPressed) StopRecordingAndSend();
            _prevPressed = pressed;

            if (!IsRecording) return;
            if (edge == null || !edge.IsConnected)
            {
                Debug.LogWarning("[VoiceInput] Edge link lost during transmission, cancelled");
                EndLocal(sent: false);
                return;
            }
            PumpMicrophone();
            if (Time.realtimeSinceStartup - _recordStartedAt >= maxRecordSeconds)
            {
                Debug.LogWarning($"[VoiceInput] max {maxRecordSeconds:0.#}s reached, sending");
                StopRecordingAndSend();
            }
        }

        // ------------------------------------------------------------------ public API

        /// Begin a transmission. Returns false if the Edge is offline or no microphone is available.
        public bool StartRecording()
        {
            if (IsRecording) return true;
            if (edge == null || !edge.IsConnected)
            {
                Debug.LogWarning("[VoiceInput] PTT ignored: Edge bridge not connected");
                return false;
            }
            if (_micClip == null && !OpenMicrophone()) return false;

            int len = _micClip.samples;
            int pos = Microphone.GetPosition(_device);
            int preRoll = keepMicrophoneOpen
                ? Mathf.Min((int)(preRollSeconds * _micRate), (int)((Time.realtimeSinceStartup - _micOpenedAt) * _micRate))
                : 0;
            preRoll = Mathf.Clamp(preRoll, 0, len - 1);
            _readPos = ((pos - preRoll) % len + len) % len;
            _resampler = new LinearResampler(_micRate, TargetSampleRate);
            _samplesSent = 0;
            _recordStartedAt = Time.realtimeSinceStartup;

            edge.SendText("{\"type\":\"AUDIO_START\",\"sample_rate\":" + TargetSampleRate +
                          ",\"channels\":1,\"format\":\"pcm_s16le\"}");
            IsRecording = true;
            RecordingStarted?.Invoke();
            return true;
        }

        /// End the transmission: flush remaining audio and send AUDIO_END (or AUDIO_CANCEL if too short).
        public void StopRecordingAndSend()
        {
            if (!IsRecording) return;
            if (edge != null && edge.IsConnected) PumpMicrophone();
            float seconds = _samplesSent / (float)TargetSampleRate;
            bool send = seconds >= minRecordSeconds;
            if (edge != null)
                edge.SendText(send ? "{\"type\":\"AUDIO_END\"}" : "{\"type\":\"AUDIO_CANCEL\"}");
            if (!send) Debug.Log($"[VoiceInput] {seconds:0.00}s < {minRecordSeconds:0.00}s, cancelled");
            EndLocal(send);
        }

        /// Abort without sending anything to STT.
        public void CancelRecording()
        {
            if (!IsRecording) return;
            edge?.SendText("{\"type\":\"AUDIO_CANCEL\"}");
            EndLocal(sent: false);
        }

        void EndLocal(bool sent)
        {
            float seconds = _samplesSent / (float)TargetSampleRate;
            IsRecording = false;
            CurrentLevel = 0f;
            if (!keepMicrophoneOpen) CloseMicrophone();
            RecordingStopped?.Invoke(seconds, sent);
        }

        // ------------------------------------------------------------------ microphone

        bool OpenMicrophone()
        {
            if (_micClip != null) return true;
            var devices = Microphone.devices;
            if (devices.Length == 0)
            {
                Debug.LogWarning("[VoiceInput] no microphone found");
                return false;
            }
            _device = string.IsNullOrEmpty(microphoneDevice) ? null : microphoneDevice;
            if (_device != null && Array.IndexOf(devices, _device) < 0)
            {
                Debug.LogWarning($"[VoiceInput] microphone '{_device}' not found, using default. Available: {string.Join(", ", devices)}");
                _device = null;
            }

            Microphone.GetDeviceCaps(_device, out int minFreq, out int maxFreq);
            _micRate = (minFreq == 0 && maxFreq == 0) ? TargetSampleRate : Mathf.Clamp(TargetSampleRate, minFreq, maxFreq);
            int ringSeconds = Mathf.CeilToInt(maxRecordSeconds + preRollSeconds) + 2;
            _micClip = Microphone.Start(_device, true, ringSeconds, _micRate);
            if (_micClip == null)
            {
                Debug.LogWarning("[VoiceInput] Microphone.Start failed");
                return false;
            }
            _micRate = _micClip.frequency;
            _micOpenedAt = Time.realtimeSinceStartup;
            Debug.Log($"[VoiceInput] mic '{ActiveDevice}' @ {_micRate} Hz" +
                      (_micRate != TargetSampleRate ? $" (resampled to {TargetSampleRate})" : ""));
            return true;
        }

        void CloseMicrophone()
        {
            if (_micClip == null) return;
            Microphone.End(_device);
            Destroy(_micClip);
            _micClip = null;
        }

        /// Read everything recorded since the last call, convert to 16 kHz mono PCM16 and send it.
        void PumpMicrophone()
        {
            if (_micClip == null) return;
            int len = _micClip.samples;
            int pos = Microphone.GetPosition(_device);
            int count = ((pos - _readPos) % len + len) % len;
            if (count == 0) return;

            int ch = _micClip.channels;
            var mono = new float[count];
            int first = Mathf.Min(count, len - _readPos);
            ReadMono(_readPos, first, mono, 0, ch);
            if (count > first) ReadMono(0, count - first, mono, first, ch); // ring buffer wrap
            _readPos = pos;

            int maxOut = _resampler.MaxOutput(count);
            if (_outBuf.Length < maxOut) _outBuf = new short[maxOut];
            int n = _resampler.Process(mono, count, _outBuf);
            if (n == 0) return;

            var bytes = new byte[n * 2];
            int peak = 0;
            for (int i = 0; i < n; i++)
            {
                short s = _outBuf[i];
                bytes[2 * i] = (byte)s;
                bytes[2 * i + 1] = (byte)(s >> 8);
                int a = s < 0 ? -s : s;
                if (a > peak) peak = a;
            }
            CurrentLevel = peak / 32768f;
            if (edge.SendBinary(bytes)) _samplesSent += n;
        }

        void ReadMono(int offset, int frames, float[] dst, int dstOffset, int channels)
        {
            if (channels == 1)
            {
                var tmp = new float[frames];
                _micClip.GetData(tmp, offset);
                Array.Copy(tmp, 0, dst, dstOffset, frames);
                return;
            }
            var inter = new float[frames * channels];
            _micClip.GetData(inter, offset);
            for (int f = 0; f < frames; f++)
            {
                float sum = 0f;
                for (int c = 0; c < channels; c++) sum += inter[f * channels + c];
                dst[dstOffset + f] = sum / channels;
            }
        }

        // ------------------------------------------------------------------ PTT input

        bool IsPttPressed()
        {
            bool pressed = false;
#if ENABLE_INPUT_SYSTEM
            var a = pttAction.action;
            if (a != null && a.enabled) pressed |= a.IsPressed();
            if (useProjectKeyBindings)
            {
                pressed |= KeyBindings.Held(KeyBindings.VoicePtt);                       // keyboard / mouse
                pressed |= _projectXrPtt != null && _projectXrPtt.IsPressed();           // VR controller
                pressed |= HosasBindings.IsActive && HosasBindings.Held(KeyBindings.VoicePtt);  // HOSAS stick (hand-aware)
            }
#endif
            return pressed || IsFallbackKeyPressed();
        }

        bool IsFallbackKeyPressed()
        {
            if (fallbackKey == KeyCode.None) return false;
#if ENABLE_LEGACY_INPUT_MANAGER
            return Input.GetKey(fallbackKey);
#elif ENABLE_INPUT_SYSTEM
            // Input System only (this project's player setting): translate the KeyCode once.
            if (_mappedKeyCode != fallbackKey)
            {
                _mappedKeyCode = fallbackKey;
                KeyCodeMap.TryMap(fallbackKey, out _fallbackInputKey, out _fallbackMouseButton);
                if (_fallbackInputKey == Key.None && _fallbackMouseButton < 0)
                    Debug.LogWarning($"[VoiceInput] KeyCode.{fallbackKey} has no Input System equivalent; use pttAction for controllers/joysticks");
            }
            if (_fallbackInputKey != Key.None)
            {
                var kb = Keyboard.current;
                return kb != null && kb[_fallbackInputKey].isPressed;
            }
            if (_fallbackMouseButton >= 0)
            {
                var m = Mouse.current;
                if (m == null) return false;
                switch (_fallbackMouseButton)
                {
                    case 0: return m.leftButton.isPressed;
                    case 1: return m.rightButton.isPressed;
                    case 2: return m.middleButton.isPressed;
                    case 3: return m.backButton.isPressed;
                    case 4: return m.forwardButton.isPressed;
                }
            }
            return false;
#else
            return false;
#endif
        }
    }

#if ENABLE_INPUT_SYSTEM
    /// Legacy KeyCode -> Input System Key / mouse button. Joystick KeyCodes are not mappable.
    static class KeyCodeMap
    {
        public static bool TryMap(KeyCode code, out Key key, out int mouseButton)
        {
            key = Key.None;
            mouseButton = -1;
            if (code >= KeyCode.Mouse0 && code <= KeyCode.Mouse6)
            {
                mouseButton = code - KeyCode.Mouse0;
                return mouseButton <= 4;
            }
            // Key orders Digit1..Digit9 then Digit0 (Digit0 = 50, Digit1 = 41): no offset from Digit0.
            if (code == KeyCode.Alpha0) { key = Key.Digit0; return true; }
            if (code >= KeyCode.Alpha1 && code <= KeyCode.Alpha9) { key = Key.Digit1 + (code - KeyCode.Alpha1); return true; }
            if (code >= KeyCode.Keypad0 && code <= KeyCode.Keypad9) { key = Key.Numpad0 + (code - KeyCode.Keypad0); return true; }
            switch (code)
            {
                case KeyCode.Return: key = Key.Enter; return true;
                case KeyCode.KeypadEnter: key = Key.NumpadEnter; return true;
                case KeyCode.KeypadPlus: key = Key.NumpadPlus; return true;
                case KeyCode.KeypadMinus: key = Key.NumpadMinus; return true;
                case KeyCode.KeypadMultiply: key = Key.NumpadMultiply; return true;
                case KeyCode.KeypadDivide: key = Key.NumpadDivide; return true;
                case KeyCode.KeypadPeriod: key = Key.NumpadPeriod; return true;
                case KeyCode.KeypadEquals: key = Key.NumpadEquals; return true;
                case KeyCode.LeftControl: key = Key.LeftCtrl; return true;
                case KeyCode.RightControl: key = Key.RightCtrl; return true;
                case KeyCode.LeftCommand: case KeyCode.LeftWindows: key = Key.LeftMeta; return true;
                case KeyCode.RightCommand: case KeyCode.RightWindows: key = Key.RightMeta; return true;
                case KeyCode.BackQuote: key = Key.Backquote; return true;
                case KeyCode.Numlock: key = Key.NumLock; return true;
                case KeyCode.ScrollLock: key = Key.ScrollLock; return true;
                case KeyCode.Print: key = Key.PrintScreen; return true;
                case KeyCode.AltGr: key = Key.AltGr; return true;  // Key.AltGr == Key.RightAlt
                case KeyCode.Menu: key = Key.ContextMenu; return true;
            }
            // Same name in both enums: A..Z, F1..F15, Space, Tab, Escape, Backspace, arrows, LeftShift, ...
            return Enum.TryParse(code.ToString(), out key) && key != Key.None;
        }
    }
#endif

    /// Streaming linear resampler, mono float -> PCM16. Keeps phase across chunks.
    sealed class LinearResampler
    {
        readonly double _step;   // source samples per output sample
        readonly bool _passthrough;
        double _t;               // next output position in source coords; -1 = previous chunk's last sample
        float _prev;

        public LinearResampler(int srcRate, int dstRate)
        {
            _step = srcRate / (double)dstRate;
            _passthrough = srcRate == dstRate;
        }

        public int MaxOutput(int inputCount) => (int)(inputCount / _step) + 2;

        public int Process(float[] src, int n, short[] dst)
        {
            if (n <= 0) return 0;
            int o = 0;
            if (_passthrough)
            {
                for (int i = 0; i < n; i++) dst[o++] = ToPcm(src[i]);
                return o;
            }
            while (_t < n - 1)
            {
                int i = (int)Math.Floor(_t);
                double frac = _t - i;
                float a = i < 0 ? _prev : src[i];
                float b = src[i + 1];
                dst[o++] = ToPcm((float)(a + (b - a) * frac));
                _t += _step;
            }
            _t -= n;
            _prev = src[n - 1];
            return o;
        }

        static short ToPcm(float v)
        {
            int s = (int)Math.Round(v * 32767f);
            return (short)(s > short.MaxValue ? short.MaxValue : s < short.MinValue ? short.MinValue : s);
        }
    }
}
