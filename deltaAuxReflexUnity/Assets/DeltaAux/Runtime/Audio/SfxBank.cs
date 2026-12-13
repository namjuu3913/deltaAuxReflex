using System;
using System.Collections.Generic;
using UnityEngine;

namespace DeltaAux.Audio
{
    /// <summary>
    /// Sound effect bank: id → AudioClip.
    ///   1) Resources/Sfx/&lt;id&gt; (wav · ogg) if present — drop in a recording with the same name to replace it
    ///   2) otherwise the synthesis recipes below (sound works without any audio files)
    /// Loops are built to join seamlessly.
    ///
    ///   weapons (mine, 2D)        gun_fire(loop) gun_spin(loop) gun_overheat rail_fire rail_reload rail_ready
    ///                             cannon_fire cannon_ready msl_fire sword_swing sword_lunge sword_hit
    ///                             flare chaff weapon_switch
    ///   hits                      hit_confirm(my round on an enemy) hull_bullet hull_blast impact_light impact_heavy
    ///   external (3D)             explosion_small explosion explosion_large ext_msl_launch msl_motor(loop) aaa_fire(loop)
    ///   ambience (loop)           engine boost boost_loop cockpit_hum
    /// </summary>
    public static class SfxBank
    {
        public const string ResourceFolder = "Sfx/";
        const int Rate = 32000;

        static readonly Dictionary<string, AudioClip> cache = new Dictionary<string, AudioClip>();

        /// <summary>Clip for id (file first, otherwise synthesized). null if there is neither a recipe nor a file.</summary>
        public static AudioClip Get(string id)
        {
            if (cache.TryGetValue(id, out var c) && c != null) return c;
            c = LoadFile(id);
            if (c == null && Recipes.TryGetValue(id, out var make))
            {
                var data = make(new System.Random(id.GetHashCode()));
                c = AudioClip.Create("sfx_" + id, Mathf.Max(data.Length, 1), 1, Rate, false);
                c.SetData(data, 0);
            }
            cache[id] = c;
            return c;
        }

        /// <summary>Only the Resources/Sfx/&lt;id&gt; file (no synthesis). null if missing.</summary>
        public static AudioClip LoadFile(string id) => Resources.Load<AudioClip>(ResourceFolder + id);

        public static bool HasRecipe(string id) => Recipes.ContainsKey(id);

        // ─────────────────────────── Synthesis recipes ───────────────────────────

        static readonly Dictionary<string, Func<System.Random, float[]>> Recipes = new Dictionary<string, Func<System.Random, float[]>>
        {
            // ── My weapons ──
            ["gun_fire"] = GunFire,
            ["gun_spin"] = r => Loop(Tone(1f, t => 0.35f * Sin(380f, t) + 0.12f * Sin(760f, t) + 0.05f * Sin(1140f, t)), 0),
            ["gun_overheat"] = r => Mix(Env(HighPass(Noise(r, 0.9f), 2500f), 0.01f, 0.85f, 3f, 0.5f), Env(Tone(0.25f, t => Sin(Lerp(900f, 400f, t / 0.25f), t)), 0.005f, 0.25f, 6f, 0.25f)),
            ["rail_fire"] = RailFire,
            ["rail_reload"] = r => Mix(Env(Tone(0.45f, t => Tri(Lerp(260f, 820f, t / 0.45f), t)), 0.02f, 0.45f, 1.5f, 0.3f), Clicks(r, 0.5f, new[] { 0.02f, 0.42f }, 0.6f)),
            ["rail_ready"] = r => Mix(Clicks(r, 0.25f, new[] { 0f, 0.06f }, 0.7f), Delay(Env(Tone(0.15f, t => Sin(1600f, t)), 0.003f, 0.15f, 8f, 0.3f), 0.08f)),
            ["cannon_fire"] = CannonFire,
            ["cannon_ready"] = r => Mix(Env(LowPass(Noise(r, 0.3f), 900f), 0.002f, 0.3f, 18f, 0.9f), Env(Tone(0.3f, t => Sin(150f, t)), 0.002f, 0.3f, 14f, 0.8f),
                                        Delay(Env(Tone(0.25f, t => Sin(2200f, t) + 0.5f * Sin(3410f, t)), 0.001f, 0.25f, 22f, 0.35f), 0.12f)),
            ["msl_fire"] = r => Whoosh(r, 1.1f, 0.03f, 300f, 4000f, 0.9f, 1.5f),
            ["sword_swing"] = r => Mix(Whoosh(r, 0.35f, 0.04f, 500f, 3500f, 0.7f, 5f), Env(Tone(0.35f, t => Sin(220f + 30f * Mathf.Sin(t * 40f), t)), 0.03f, 0.35f, 4f, 0.25f)),
            ["sword_lunge"] = r => Mix(Whoosh(r, 0.65f, 0.08f, 300f, 4500f, 0.9f, 3f), Env(Tone(0.65f, t => Sin(Lerp(160f, 320f, t / 0.65f), t)), 0.05f, 0.65f, 2.5f, 0.35f)),
            ["sword_hit"] = r => Mix(Env(HighPass(Noise(r, 0.45f), 1500f), 0.001f, 0.45f, 7f, 0.8f), Metal(0.45f, new[] { 1800f, 2710f, 4100f }, 9f, 0.4f),
                                     Env(LowPass(Noise(r, 0.2f), 500f), 0.001f, 0.2f, 20f, 0.9f)),
            ["flare"] = r => Mix(Env(LowPass(Noise(r, 0.12f), 1200f), 0.001f, 0.12f, 30f, 1f), Env(Tone(0.1f, t => Sin(300f, t)), 0.001f, 0.1f, 30f, 0.6f),
                                 Delay(Env(BandPass(Noise(r, 0.5f), 3000f, 0.6f), 0.02f, 0.5f, 5f, 0.25f), 0.03f)),
            ["chaff"] = r => Mix(Env(LowPass(Noise(r, 0.1f), 1500f), 0.001f, 0.1f, 35f, 0.9f), Delay(Env(Crackle(r, 0.5f, 900f), 0.01f, 0.5f, 5f, 0.4f), 0.02f)),
            ["weapon_switch"] = r => Mix(Clicks(r, 0.15f, new[] { 0f, 0.07f }, 0.6f), Env(Tone(0.12f, t => Sin(700f, t)), 0.002f, 0.12f, 25f, 0.15f)),

            // ── Hits ──
            ["hit_confirm"] = r => Mix(Env(Tone(0.06f, t => Sin(2600f, t)), 0.001f, 0.06f, 50f, 0.45f), Env(HighPass(Noise(r, 0.03f), 3000f), 0.001f, 0.03f, 80f, 0.3f)),
            ["hull_bullet"] = r => Mix(Env(Noise(r, 0.25f), 0.001f, 0.25f, 30f, 0.8f), Metal(0.3f, new[] { 520f, 1370f, 2110f, 3300f }, 14f, 0.55f)),
            ["hull_blast"] = r => Mix(Boom(r, 1.3f, 700f, 38f, 1f), Delay(Crackle(r, 0.8f, 2500f, 0.35f), 0.08f), Metal(0.8f, new[] { 310f, 870f, 1490f }, 6f, 0.3f)),
            ["impact_light"] = r => Mix(Env(LowPass(Noise(r, 0.3f), 1200f), 0.002f, 0.3f, 14f, 0.8f), Metal(0.3f, new[] { 420f, 1130f }, 12f, 0.25f)),
            ["impact_heavy"] = r => Mix(Boom(r, 0.9f, 500f, 55f, 1f), Delay(Crackle(r, 0.6f, 1500f, 0.5f), 0.03f), Metal(0.7f, new[] { 240f, 690f, 1210f }, 5f, 0.3f)),

            // ── External (3D) ──
            ["explosion_small"] = r => Mix(Boom(r, 0.6f, 1800f, 90f, 0.8f), Crackle(r, 0.4f, 3000f, 0.3f)),
            ["explosion"] = r => Mix(Boom(r, 1.8f, 1200f, 50f, 1f), Delay(Crackle(r, 1.2f, 2200f, 0.35f), 0.05f)),
            ["explosion_large"] = r => Mix(Boom(r, 3.2f, 900f, 32f, 1f), Delay(Crackle(r, 2.2f, 1800f, 0.4f), 0.1f), Delay(Boom(r, 2.4f, 300f, 25f, 0.6f), 0.15f)),
            ["ext_msl_launch"] = r => Whoosh(r, 1.6f, 0.02f, 200f, 3000f, 1f, 1.2f),
            ["msl_motor"] = r => Loop(Mix(LowPass(Noise(r, 1.3f), 1400f, 0.9f), Scale(Crackle(r, 1.3f, 2500f), 0.25f)), (int)(0.3f * Rate)),
            ["aaa_fire"] = r => PulseLoop(r, 0.6f, 40f, 0.012f, 700f, 70f),

            // ── Ambience ──
            ["engine"] = r => Loop(Mix(Scale(LowPass(Noise(r, 2.5f), 260f), 1.4f),
                                       Tone(2.5f, t => 0.22f * Sin(55f, t) + 0.12f * Sin(110.5f, t) + 0.05f * Sin(166f, t))), (int)(0.5f * Rate)),
            ["boost"] = r => Mix(Boom(r, 0.5f, 600f, 45f, 0.8f), Whoosh(r, 0.9f, 0.05f, 400f, 2500f, 0.8f, 2f)),
            ["boost_loop"] = r => Loop(Scale(BandPass(Noise(r, 1.5f), 900f, 0.9f), 1.2f), (int)(0.4f * Rate)),
            ["cockpit_hum"] = r => Loop(Mix(Tone(2f, t => 0.25f * Sin(60f, t) + 0.12f * Sin(120f, t) + 0.04f * Sin(180f, t) + 0.02f * Sin(1000f, t)),
                                            Scale(LowPass(Noise(r, 2.3f), 600f), 0.12f)), (int)(0.3f * Rate)),
        };

        // ── Composite recipes ──
        static float[] GunFire(System.Random r) => PulseLoop(r, 0.5f, 100f, 0.006f, 2200f, 85f);   // 6000 rounds per minute = 100 Hz

        static float[] RailFire(System.Random r)
        {
            var crack = Env(HighPass(Noise(r, 0.05f), 1500f), 0.0005f, 0.05f, 60f, 1f);
            var zap = Env(Tone(0.45f, t => Saw(Lerp(2600f, 180f, Mathf.Sqrt(t / 0.45f)), t)), 0.001f, 0.45f, 6f, 0.4f);
            var thump = Env(Tone(0.3f, t => Sin(Lerp(90f, 40f, t / 0.3f), t)), 0.001f, 0.3f, 10f, 0.8f);
            return Mix(crack, LowPass(zap, 5000f), thump);
        }

        static float[] CannonFire(System.Random r) =>
            Mix(Boom(r, 1.4f, 900f, 42f, 1f), Env(HighPass(Noise(r, 0.06f), 1000f), 0.0005f, 0.06f, 50f, 0.8f), Delay(Metal(0.5f, new[] { 180f, 460f }, 6f, 0.2f), 0.05f));

        /// <summary>Explosion · cannon report: low-band noise + low sine 'thump' + long tail.</summary>
        static float[] Boom(System.Random r, float len, float cutoff, float thumpHz, float amp)
        {
            var body = Env(LowPass(Noise(r, len), cutoff, 0.9f), 0.003f, len, 3.2f / len * 1.6f, amp);
            var thump = Env(Tone(len, t => Sin(thumpHz * (1f - 0.4f * t / len), t)), 0.002f, len, 4f / len * 1.5f, amp * 0.9f);
            return Mix(body, thump);
        }

        /// <summary>Whoosh — band-pass noise whose brightness rises lo → hi and falls back.</summary>
        static float[] Whoosh(System.Random r, float len, float attack, float lo, float hi, float amp, float decay)
        {
            int n = N(len);
            var src = Noise(r, len);
            var o = new float[n];
            float low = 0f, band = 0f;
            for (int i = 0; i < n; i++)
            {
                float t = (float)i / n;
                float fc = Mathf.Lerp(lo, hi, Mathf.Sin(Mathf.PI * Mathf.Min(t * 1.6f, 1f)) * (t < 0.6f ? 1f : 1f - (t - 0.6f)));
                float f = 2f * Mathf.Sin(Mathf.PI * Mathf.Min(fc, Rate / 6f) / Rate);
                low += f * band;
                float high = src[i] - low - 0.7f * band;
                band += f * high;
                o[i] = band * 0.9f;
            }
            return Env(o, attack, len, decay, amp);
        }

        /// <summary>Rapid-fire loop: short noise bursts at freq Hz + a low 'thud'. Loops on a whole number of rounds.</summary>
        static float[] PulseLoop(System.Random r, float len, float freq, float pulseLen, float cutoff, float thumpHz)
        {
            int n = N(len);
            var o = new float[n];
            int period = Mathf.RoundToInt(Rate / freq);
            n = n / period * period;
            Array.Resize(ref o, n);
            int pl = Mathf.Max(N(pulseLen), 1), tl = Mathf.Min(period, N(0.02f));
            for (int s = 0; s < n; s += period)
            {
                float jitter = 0.8f + 0.4f * (float)r.NextDouble();
                for (int j = 0; j < pl && s + j < n; j++)
                    o[s + j] += ((float)r.NextDouble() * 2f - 1f) * Mathf.Exp(-6f * j / pl) * 0.8f * jitter;
                for (int j = 0; j < tl && s + j < n; j++)
                    o[s + j] += Mathf.Sin(2f * Mathf.PI * thumpHz * j / Rate) * Mathf.Exp(-5f * j / tl) * 0.6f;
            }
            return Normalize(LowPass(o, cutoff), 0.85f);
        }

        static float[] Metal(float len, float[] partials, float decay, float amp)
        {
            var o = Tone(len, t =>
            {
                float v = 0f;
                for (int k = 0; k < partials.Length; k++) v += Sin(partials[k], t) * Mathf.Exp(-decay * (1f + 0.5f * k) * t) / (1f + k * 0.6f);
                return v;
            });
            return Env(o, 0.0008f, len, 0f, amp);
        }

        static float[] Clicks(System.Random r, float len, float[] at, float amp)
        {
            var o = new float[N(len)];
            foreach (var a in at)
            {
                int s = N(a), cl = N(0.012f);
                for (int j = 0; j < cl && s + j < o.Length; j++)
                    o[s + j] += (((float)r.NextDouble() * 2f - 1f) * 0.6f + Mathf.Sin(2f * Mathf.PI * 3200f * j / Rate) * 0.5f) * Mathf.Exp(-9f * j / cl) * amp;
            }
            return o;
        }

        /// <summary>Crackle — sparse short popping grains (explosion tail · chaff · rocket sparks).</summary>
        static float[] Crackle(System.Random r, float len, float cutoff, float amp = 1f)
        {
            int n = N(len);
            var o = new float[n];
            for (int i = 0; i < n; i++)
            {
                float t = (float)i / n;
                if (r.NextDouble() < 0.004 * (1f - 0.7f * t))
                {
                    int gl = N(0.002f + 0.004f * (float)r.NextDouble());
                    float g = ((float)r.NextDouble() * 0.7f + 0.3f) * (r.NextDouble() < 0.5 ? -1f : 1f);
                    for (int j = 0; j < gl && i + j < n; j++) o[i + j] += g * Mathf.Exp(-5f * j / gl);
                }
            }
            return Scale(HighPass(o, cutoff * 0.3f), amp);
        }

        // ─────────────────────────── Basic tools ───────────────────────────

        static int N(float seconds) => Mathf.Max(0, (int)(seconds * Rate));
        static float Lerp(float a, float b, float t) => Mathf.Lerp(a, b, t);

        // computed directly from t without phase accumulation — approximate for sweeping frequencies (fine for short effects)
        static float Sin(float hz, float t) => Mathf.Sin(2f * Mathf.PI * hz * t);
        static float Saw(float hz, float t) { float p = hz * t; return 2f * (p - Mathf.Floor(p)) - 1f; }
        static float Tri(float hz, float t) { float p = hz * t; p -= Mathf.Floor(p); return 1f - 4f * Mathf.Abs(p - 0.5f); }

        static float[] Tone(float len, Func<float, float> f)
        {
            var o = new float[N(len)];
            for (int i = 0; i < o.Length; i++) o[i] = f((float)i / Rate);
            return o;
        }

        static float[] Noise(System.Random r, float len)
        {
            var o = new float[N(len)];
            for (int i = 0; i < o.Length; i++) o[i] = (float)r.NextDouble() * 2f - 1f;
            return o;
        }

        static float[] LowPass(float[] x, float hz, float gain = 1f)
        {
            float a = 1f - Mathf.Exp(-2f * Mathf.PI * hz / Rate), y = 0f, y2 = 0f;
            var o = new float[x.Length];
            for (int i = 0; i < x.Length; i++) { y += a * (x[i] - y); y2 += a * (y - y2); o[i] = y2 * gain; }   // 2 stages (12 dB/oct)
            return Normalize(o, Peak(x) * gain);
        }

        static float[] HighPass(float[] x, float hz)
        {
            float a = 1f - Mathf.Exp(-2f * Mathf.PI * hz / Rate), y = 0f;
            var o = new float[x.Length];
            for (int i = 0; i < x.Length; i++) { y += a * (x[i] - y); o[i] = x[i] - y; }
            return o;
        }

        static float[] BandPass(float[] x, float hz, float gain) => Scale(HighPass(LowPass(x, hz * 1.6f), hz * 0.6f), gain);

        /// <summary>Envelope: linear rise over attack (s) → exp(-decay·t) decay, 10 ms fade at the end. decay 0 = sustain.</summary>
        static float[] Env(float[] x, float attack, float len, float decay, float amp)
        {
            int n = Mathf.Min(x.Length, N(len)), a = Mathf.Max(N(attack), 1), fo = Mathf.Min(N(0.01f), n);
            var o = new float[n];
            for (int i = 0; i < n; i++)
            {
                float t = (float)i / Rate;
                float e = Mathf.Min(1f, (float)i / a) * Mathf.Exp(-decay * t);
                if (i > n - fo) e *= (float)(n - i) / fo;
                o[i] = x[i] * e * amp;
            }
            return o;
        }

        static float[] Delay(float[] x, float seconds)
        {
            var o = new float[x.Length + N(seconds)];
            Array.Copy(x, 0, o, N(seconds), x.Length);
            return o;
        }

        static float[] Scale(float[] x, float k)
        {
            var o = new float[x.Length];
            for (int i = 0; i < x.Length; i++) o[i] = x[i] * k;
            return o;
        }

        static float Peak(float[] x)
        {
            float p = 0f;
            foreach (var v in x) p = Mathf.Max(p, Mathf.Abs(v));
            return p;
        }

        static float[] Normalize(float[] x, float peak)
        {
            float p = Peak(x);
            return p < 1e-6f ? x : Scale(x, peak / p);
        }

        /// <summary>Scales down if the summed peak exceeds 0.9.</summary>
        static float[] Mix(params float[][] parts)
        {
            int n = 0;
            foreach (var p in parts) n = Mathf.Max(n, p.Length);
            var o = new float[n];
            foreach (var p in parts)
                for (int i = 0; i < p.Length; i++) o[i] += p[i];
            return Peak(o) > 0.9f ? Normalize(o, 0.9f) : o;
        }

        /// <summary>For loops: overlaps (crossfades) the last xfade samples with the start to remove the seam. Result length = original − xfade.</summary>
        static float[] Loop(float[] x, int xfade)
        {
            if (xfade <= 0 || xfade * 2 >= x.Length) return x;
            int n = x.Length - xfade;
            var o = new float[n];
            Array.Copy(x, o, n);
            for (int i = 0; i < xfade; i++)
            {
                float k = (float)i / xfade;
                o[i] = x[i] * k + x[n + i] * (1f - k);
            }
            return o;
        }
    }
}
