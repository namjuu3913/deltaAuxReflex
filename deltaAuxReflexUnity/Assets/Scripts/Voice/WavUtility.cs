// WavUtility — WAV header parsing and PCM <-> float / AudioClip conversion.
// Handles both TTS payload shapes: WAV (RIFF header, 8/16/24/32-bit PCM or 32-bit float)
// and raw little-endian PCM16 with an out-of-band sample rate.

using System;
using System.IO;
using System.Text;
using UnityEngine;

namespace DeltaAux.Voice
{
    public struct WavInfo
    {
        public int Channels;
        public int SampleRate;
        public int BitsPerSample;
        public int AudioFormat;   // 1 = PCM, 3 = IEEE float
        public int DataOffset;    // byte offset of the first sample
        public int DataLength;    // bytes of sample data available in the buffer

        public int BytesPerSample => BitsPerSample / 8;
        public bool IsFloat => AudioFormat == 3;
    }

    public static class WavUtility
    {
        const int FormatPcm = 1, FormatFloat = 3, FormatExtensible = 0xFFFE;

        public static bool IsWav(byte[] data, int length) =>
            length >= 12 && data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F' &&
            data[8] == 'W' && data[9] == 'A' && data[10] == 'V' && data[11] == 'E';

        /// Parse a (possibly partial / streamed) WAV header. Returns false until the "data"
        /// chunk header has been seen. A 0 or 0xFFFFFFFF data size (streaming) means "rest of buffer".
        public static bool TryParseHeader(byte[] data, int length, out WavInfo info)
        {
            info = default;
            if (!IsWav(data, length)) return false;
            bool haveFmt = false;
            int pos = 12;
            while (pos + 8 <= length)
            {
                int size = BitConverter.ToInt32(data, pos + 4);
                bool isFmt = data[pos] == 'f' && data[pos + 1] == 'm' && data[pos + 2] == 't' && data[pos + 3] == ' ';
                bool isData = data[pos] == 'd' && data[pos + 1] == 'a' && data[pos + 2] == 't' && data[pos + 3] == 'a';
                if (isFmt)
                {
                    if (pos + 8 + 16 > length) return false;
                    int f = pos + 8;
                    info.AudioFormat = BitConverter.ToUInt16(data, f);
                    info.Channels = BitConverter.ToUInt16(data, f + 2);
                    info.SampleRate = BitConverter.ToInt32(data, f + 4);
                    info.BitsPerSample = BitConverter.ToUInt16(data, f + 14);
                    if (info.AudioFormat == FormatExtensible && size >= 40 && pos + 8 + 26 <= length)
                        info.AudioFormat = BitConverter.ToUInt16(data, f + 24); // SubFormat GUID's first field
                    haveFmt = true;
                }
                else if (isData)
                {
                    if (!haveFmt) return false;
                    info.DataOffset = pos + 8;
                    int available = length - info.DataOffset;
                    info.DataLength = (size <= 0 || size > available) ? available : size; // 0 / -1 = streaming
                    return info.Channels > 0 && info.SampleRate > 0 && info.BitsPerSample > 0;
                }
                if (size < 0) return false;
                pos += 8 + size + (size & 1); // chunks are word aligned
            }
            return false;
        }

        /// Decode interleaved samples to floats in [-1, 1]. Returns the number of floats written.
        public static int ToFloats(byte[] src, int offset, int byteCount, int bitsPerSample, bool isFloat,
                                   float[] dst, int dstOffset)
        {
            int bps = bitsPerSample / 8;
            int n = byteCount / bps;
            for (int i = 0, b = offset; i < n; i++, b += bps)
            {
                float v;
                switch (bps)
                {
                    case 1: v = (src[b] - 128) / 128f; break;
                    case 2: v = (short)(src[b] | (src[b + 1] << 8)) / 32768f; break;
                    case 3: v = ((src[b] << 8 | src[b + 1] << 16 | src[b + 2] << 24) >> 8) / 8388608f; break;
                    case 4: v = isFloat ? BitConverter.ToSingle(src, b) : BitConverter.ToInt32(src, b) / 2147483648f; break;
                    default: v = 0f; break;
                }
                dst[dstOffset + i] = v;
            }
            return n;
        }

        public static int Pcm16ToFloats(byte[] src, int offset, int byteCount, float[] dst, int dstOffset) =>
            ToFloats(src, offset, byteCount, 16, false, dst, dstOffset);

        /// Floats -> little-endian PCM16 bytes.
        public static byte[] FloatsToPcm16(float[] src, int count)
        {
            var bytes = new byte[count * 2];
            for (int i = 0; i < count; i++)
            {
                int s = Mathf.Clamp(Mathf.RoundToInt(src[i] * 32767f), short.MinValue, short.MaxValue);
                bytes[2 * i] = (byte)s;
                bytes[2 * i + 1] = (byte)(s >> 8);
            }
            return bytes;
        }

        /// Whole WAV file (any supported bit depth) -> AudioClip. Null if unreadable.
        public static AudioClip ToAudioClip(byte[] wav, string name = "wav")
        {
            if (wav == null || !TryParseHeader(wav, wav.Length, out var info)) return null;
            if (info.AudioFormat != FormatPcm && info.AudioFormat != FormatFloat)
            {
                Debug.LogWarning($"[WavUtility] unsupported WAV format {info.AudioFormat}");
                return null;
            }
            int frames = info.DataLength / (info.BytesPerSample * info.Channels);
            if (frames <= 0) return null;
            var samples = new float[frames * info.Channels];
            ToFloats(wav, info.DataOffset, frames * info.Channels * info.BytesPerSample, info.BitsPerSample,
                     info.IsFloat, samples, 0);
            var clip = AudioClip.Create(name, frames, info.Channels, info.SampleRate, false);
            clip.SetData(samples, 0);
            return clip;
        }

        /// Raw PCM16 LE -> AudioClip.
        public static AudioClip FromPcm16(byte[] pcm, int sampleRate, int channels, string name = "pcm")
        {
            int frames = pcm.Length / (2 * channels);
            if (frames <= 0) return null;
            var samples = new float[frames * channels];
            Pcm16ToFloats(pcm, 0, frames * channels * 2, samples, 0);
            var clip = AudioClip.Create(name, frames, channels, sampleRate, false);
            clip.SetData(samples, 0);
            return clip;
        }

        /// Either payload shape -> AudioClip (WAV detected by its RIFF header).
        public static AudioClip ToAudioClipAuto(byte[] data, int rawPcmSampleRate, int rawPcmChannels = 1, string name = "audio") =>
            IsWav(data, data.Length) ? ToAudioClip(data, name) : FromPcm16(data, rawPcmSampleRate, rawPcmChannels, name);

        /// PCM16 LE -> WAV bytes.
        public static byte[] EncodeWav(byte[] pcm16, int sampleRate, int channels)
        {
            using (var ms = new MemoryStream(44 + pcm16.Length))
            using (var w = new BinaryWriter(ms))
            {
                w.Write(Encoding.ASCII.GetBytes("RIFF"));
                w.Write(36 + pcm16.Length);
                w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
                w.Write(16);
                w.Write((short)FormatPcm);
                w.Write((short)channels);
                w.Write(sampleRate);
                w.Write(sampleRate * channels * 2);
                w.Write((short)(channels * 2));
                w.Write((short)16);
                w.Write(Encoding.ASCII.GetBytes("data"));
                w.Write(pcm16.Length);
                w.Write(pcm16);
                return ms.ToArray();
            }
        }

        /// AudioClip -> 16-bit WAV bytes (debug: dump what the mic captured).
        public static byte[] FromAudioClip(AudioClip clip)
        {
            var samples = new float[clip.samples * clip.channels];
            clip.GetData(samples, 0);
            return EncodeWav(FloatsToPcm16(samples, samples.Length), clip.frequency, clip.channels);
        }
    }
}
