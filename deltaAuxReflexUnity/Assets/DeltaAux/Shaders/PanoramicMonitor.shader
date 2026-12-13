// 360° all-around monitor — the inner surface of a sphere surrounding the pilot. All UI appears only on this screen.
// The eye is inside the sphere, so each view ray crosses the surface exactly once; Cull Off = drawing only the inner face (independent of winding).
// Body-relative directions are in object space (the sphere rotates with the cockpit, so +Z = nose, +Y = hull up).
//
// Layers (bottom → top, premultiplied compositing):
//   ① outside battlefield (pass-through)
//   ② display surface: the middle band is surrounded by tall rectangular panels (_Columns panels, ±_BandDeg up/down),
//      above/below the band is a seamless dome. No screen effects — only thin light lines at panel edges. Tunnel-vision blackout · hit ripple · warning ripple · glitch
//   ②' angle gauges (same as the existing HUD style, world-fixed on the monitor):
//      1 heading rail — double line + slanted ticks (5°) + labels (10°, N E S W), always locked to the true horizon, outside the left/right pitch bands (the front between the bands stays empty)
//      2 pitch tapes — bands wrapping the sphere at _TapeOffsetDeg left/right of the nose (do not converge at the poles): spine + inner ticks (2° · 10°)
//                       + labels (10°), continuing over the head to behind the back, always truly vertical + current pitch pointer (diamond)
//      no heading rail inside the front main panel (_HideOnMainPanel; pitch bands stay visible). All white
//   ③ instrument windows (_PanelC/_PanelL/_PanelR — angle rects _RectC/L/R = center yaw, center pitch, width°, height°; _WindowMask enables per window)
//      default: left · right windows only. The central HUD is drawn 1:1 at true angles on the ④ AR front face
//   ④ AR layer (_Ar0.._Ar5 — textures captured from the 6 faces of a hull-fixed cube, sampled by direction → central HUD · target markers in their true directions)
//
// Parameters driven by scripts:
//   _Hit       0..1  hit ripple — as it falls from 1 to 0, a red ring travels nose → rear + a flash
//   _Glitch    0..1  noise · glitch bands (on hit · during panic) — UI also shifts sideways per band
//   _WarnWave  0..1  outer warning border ripple (panic)
Shader "DeltaAux/PanoramicMonitor"
{
    Properties
    {
        _Tint ("Display Tint", Color) = (1, 1, 1, 1)
        [Header(Display Panels)]
        _Columns ("Panels Around (360°)", Float) = 12
        _ColumnOffsetDeg ("Panel Offset (°, 0 = panel centered on nose)", Float) = 0
        _BandDeg ("Panel Band Half Height (°) — above / below = dome", Range(10, 80)) = 45
        _SeamDeg ("Border Line Width (°)", Range(0, 1)) = 0.05
        _SeamOpacity ("Border Line Opacity", Range(0, 1)) = 0.06
        _SeamColor ("Border Line Color", Color) = (1, 1, 1, 1)

        [Header(Angle Gauges . HUD style . world fixed)]
        _GaugeOn ("Gauges On", Float) = 1
        _GaugeColor ("Gauge Color", Color) = (1, 1, 1, 1)
        _GaugeLineDeg ("Line Width (°)", Range(0.02, 0.5)) = 0.18
        _LabelDeg ("Label Height (°)", Range(0.3, 4)) = 0.8
        _LabelOpacity ("Label Opacity", Range(0, 1)) = 0.85
        _RailOpacity ("Heading Rail Opacity", Range(0, 1)) = 0.62
        _RailHalfDeg ("Heading Rail Half Gap (°)", Range(0.3, 5)) = 1.1
        _HatchDeg ("Heading Hatch Length (°)", Range(0.2, 5)) = 1.06
        _RailGapDeg ("Heading Rail Extra Gap Around Nose (°)", Range(0, 90)) = 0
        _TapeOpacity ("Pitch Tape Opacity", Range(0, 1)) = 1
        _TapeOffsetDeg ("Pitch Tapes Left / Right of Nose (°)", Range(5, 90)) = 31.7
        _PointerDeg ("Pitch Pointer Size (°)", Range(0.5, 10)) = 4.2
        _HideOnMainPanel ("No Heading Rail On Main (front) Panel", Float) = 1


        _Hit ("Hit Pulse", Range(0, 1)) = 0
        _Glitch ("Noise / Glitch", Range(0, 1)) = 0
        _WarnWave ("Warning Border Wave", Range(0, 1)) = 0
        _WarnColor ("Warning Color", Color) = (1, 0.18, 0.12, 1)

        [Header(UI)]
        _UiEmission ("UI Emission", Range(0, 4)) = 1.3
        _WindowGlass ("Window Glass (a = opacity)", Color) = (1, 1, 1, 0.08)
        _WindowEdge ("Window Edge Glow", Range(0, 1)) = 0.4
        [NoScaleOffset] _PanelC ("Center Window", 2D) = "black" {}
        [NoScaleOffset] _PanelL ("Left Window", 2D) = "black" {}
        [NoScaleOffset] _PanelR ("Right Window", 2D) = "black" {}
        _RectC ("Center Rect (yaw, pitch, w, h deg)", Vector) = (0, -32, 16, 17.6)
        _RectL ("Left Rect", Vector) = (-18, -32, 16, 17.6)
        _RectR ("Right Rect", Vector) = (18, -32, 16, 17.6)
        _WindowsOn ("Windows On", Float) = 0
        _WindowMask ("Window Mask (C, L, R)", Vector) = (0, 1, 1, 0)
        [NoScaleOffset] _Ar0 ("AR +Z (front)", 2D) = "black" {}
        [NoScaleOffset] _Ar1 ("AR +X (right)", 2D) = "black" {}
        [NoScaleOffset] _Ar2 ("AR -Z (back)", 2D) = "black" {}
        [NoScaleOffset] _Ar3 ("AR -X (left)", 2D) = "black" {}
        [NoScaleOffset] _Ar4 ("AR +Y (up)", 2D) = "black" {}
        [NoScaleOffset] _Ar5 ("AR -Y (down)", 2D) = "black" {}
        _ArScale ("AR uv scale (1/tan(half fov))", Float) = 1
        _ArOn ("AR On", Float) = 0
    }

    SubShader
    {
        Tags { "RenderType" = "Transparent" "Queue" = "Transparent" "RenderPipeline" = "UniversalPipeline" "IgnoreProjector" = "True" }

        Pass
        {
            Name "PanoramicMonitor"
            Tags { "LightMode" = "UniversalForward" }
            Blend One OneMinusSrcAlpha
            ZWrite Off
            ZTest LEqual
            Cull Off

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            TEXTURE2D(_PanelC); TEXTURE2D(_PanelL); TEXTURE2D(_PanelR);
            TEXTURE2D(_Ar0); TEXTURE2D(_Ar1); TEXTURE2D(_Ar2); TEXTURE2D(_Ar3); TEXTURE2D(_Ar4); TEXTURE2D(_Ar5);
            SamplerState hud_linear_clamp_sampler;
            float _HudBrightness;   // global (PanoramicMonitor.uiBrightness) — 1 if 0 (unset)   // inline sampler (9 textures share one sampler)

            CBUFFER_START(UnityPerMaterial)
                half4 _Tint;
                float _Columns;
                float _ColumnOffsetDeg;
                float _BandDeg;
                float _SeamDeg;
                half _SeamOpacity;
                half4 _SeamColor;
                float _GaugeOn;
                half4 _GaugeColor;
                float _GaugeLineDeg;
                float _LabelDeg;
                half _LabelOpacity;
                half _RailOpacity;
                float _RailHalfDeg;
                float _HatchDeg;
                float _RailGapDeg;
                half _TapeOpacity;
                float _TapeOffsetDeg;
                float _PointerDeg;
                float _HideOnMainPanel;
                half _Hit;
                half _Glitch;
                half _WarnWave;
                half4 _WarnColor;
                half _UiEmission;
                half4 _WindowGlass;
                half _WindowEdge;
                float4 _RectC;
                float4 _RectL;
                float4 _RectR;
                float _WindowsOn;
                float4 _WindowMask;
                float _ArScale;
                float _ArOn;
            CBUFFER_END

            struct Attributes
            {
                float4 positionOS : POSITION;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 dirOS : TEXCOORD0;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            Varyings vert(Attributes v)
            {
                Varyings o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.positionCS = TransformObjectToHClip(v.positionOS.xyz);
                o.dirOS = v.positionOS.xyz;
                return o;
            }

            float Hash(float2 p)
            {
                p = frac(p * float2(123.34, 456.21));
                p += dot(p, p + 45.32);
                return frac(p.x * p.y);
            }

            // coverage of one line (dist, width, pixel size all in °)
            float LineA(float dist, float width, float px)
            {
                return 1.0 - smoothstep(width * 0.5 - px * 0.5, width * 0.5 + px, abs(dist));
            }

            float WrapDeg(float x) { return x - 360.0 * round(x / 360.0); }

            // 3 × 5 pixel glyphs: 0-9, 10 N, 11 E, 12 S, 13 W, 14 '-', 15 blank
            static const int kFont[16] = { 31599, 11415, 29671, 29647, 23497, 31183, 31215, 29257, 31727, 31695,
                                           24573, 31207, 31183, 23549, 448, 0 };

            float GlyphBit(int c, int col, int row)
            {
                if (col < 0 || col > 2 || row < 0 || row > 4) return 0.0;
                int bit = (4 - row) * 3 + (2 - col);   // row 0 = bottom
                return (float)((kFont[clamp(c, 0, 15)] >> bit) & 1);
            }

            // 3-character label: q = relative to the label center (°, x right · y up), h = glyph height (°). Smoothed with 4-point supersampling
            float Label3(float2 q, float h, int c0, int c1, int c2, int count, float px)
            {
                float s = h / 5.0;                       // one pixel cell
                float wPx = count * 4.0 - 1.0;
                if (abs(q.x) > (wPx * 0.5 + 1.0) * s || abs(q.y) > 3.5 * s) return 0.0;
                float acc = 0.0;
                [unroll] for (int k = 0; k < 4; k++)
                {
                    float2 o = (float2(k & 1, k >> 1) - 0.5) * px * 0.5;
                    float2 g = (q + o) / s + float2(wPx * 0.5, 2.5);
                    int ci = (int)floor(g.x / 4.0);
                    int col = (int)floor(g.x - ci * 4.0);
                    int row = (int)floor(g.y);
                    int c = ci == 0 ? c0 : ci == 1 ? c1 : c2;
                    acc += (ci >= 0 && ci < count && g.x >= 0.0) ? GlyphBit(c, col, row) : 0.0;
                }
                return acc * 0.25;
            }

            // number label (prefixed with '-' if negative, 0..999)
            float Number(float2 q, float h, int v, float px)
            {
                int a = abs(v);
                bool neg = v < 0;
                if (a >= 100) return Label3(q, h, a / 100, (a / 10) % 10, a % 10, 3, px);
                if (a >= 10) return neg ? Label3(q, h, 14, a / 10, a % 10, 3, px) : Label3(q, h, a / 10, a % 10, 15, 2, px);
                return neg ? Label3(q, h, 14, a, 15, 2, px) : Label3(q, h, a, 15, 15, 1, px);
            }

            float LabelWidth(int v, float h)
            {
                int a = abs(v);
                int n = (a >= 10 ? 2 : 1) + (v < 0 ? 1 : 0);
                return (n * 4.0 - 1.0) * h / 5.0;
            }

            // angle gauges (existing HUD style) — w = world direction, nose = nose world direction, railVis = heading rail visible (main panel hides it). Premultiplied color
            half4 Gauges(float3 w, float3 nose, float px, float railVis)
            {
                float H = degrees(atan2(w.x, w.z));
                float E = degrees(asin(clamp(w.y, -1.0, 1.0)));
                float cE = max(cos(radians(E)), 0.02);
                float nH = degrees(atan2(nose.x, nose.z));
                float nE = degrees(asin(clamp(nose.y, -1.0, 1.0)));
                float lw = _GaugeLineDeg;
                float lineA = 0.0, labelA = 0.0, fill = 0.0;

                // coordinates relative to the vertical plane spanned by the nose's horizontal direction F and world up (shared by pitch bands and rail ends)
                float3 F = normalize(float3(nose.x, 0.0, nose.z) + float3(0.0, 0.0, 1e-5));
                float3 Rt = float3(F.z, 0.0, -F.x);                             // right (Unity: up × forward)
                float lat = degrees(asin(clamp(dot(w, Rt), -1.0, 1.0)));       // sideways from the vertical plane (°)
                float th = degrees(atan2(w.y, dot(w, F)));                      // angle on the ring (-180..180)

                // ── 1 heading rail (world horizontal, outside the left/right pitch bands) ──
                float lineR = 0.0, labelR = 0.0;
                float dN = WrapDeg(H - nH);
                float side = dN >= 0.0 ? 1.0 : -1.0;
                float g = _RailHalfDeg, hl = _HatchDeg;
                if (abs(dN) >= _RailGapDeg && abs(E) < g + hl + 1.0)
                {
                    lineR = max(lineR, max(LineA(E - g, lw, px), LineA(E + g, lw, px)) * _RailOpacity);
                    // ticks (every 5°, slanted toward the nose — same shape as the Godot rail)
                    float lean = -0.6 * hl * side;
                    float k = 1.0 / sqrt(1.0 + 0.36);   // perpendicular distance correction for slanted lines
                    if (E > g && E < g + hl)
                    {
                        float xl = lean * (E - g) / hl;
                        float hc = round((H - xl / cE) / 5.0) * 5.0;
                        lineR = max(lineR, LineA((WrapDeg(H - hc) * cE - xl) * k, lw, px) * _RailOpacity * 0.5);
                    }
                    if (E < -g && E > -g - hl)
                    {
                        float xl = -lean * (-g - E) / hl;
                        float hc = round((H - xl / cE) / 5.0) * 5.0;
                        lineR = max(lineR, LineA((WrapDeg(H - hc) * cE - xl) * k, lw, px) * _RailOpacity * 0.5);
                    }
                    // labels (every 10°, between the two lines)
                    if (abs(E) < g)
                    {
                        float h10 = round(H / 10.0) * 10.0;
                        int hd = (int)round(fmod(h10 + 360.0, 360.0));
                        float2 q = float2(WrapDeg(H - h10) * cE, E);
                        float lab;
                        if (hd == 0) lab = Label3(q, _LabelDeg, 10, 15, 15, 1, px);
                        else if (hd == 90) lab = Label3(q, _LabelDeg, 11, 15, 15, 1, px);
                        else if (hd == 180) lab = Label3(q, _LabelDeg, 12, 15, 15, 1, px);
                        else if (hd == 270) lab = Label3(q, _LabelDeg, 13, 15, 15, 1, px);
                        else lab = Label3(q, _LabelDeg, hd / 100, (hd / 10) % 10, hd % 10, 3, px);
                        labelR = max(labelR, lab);
                    }
                }
                // only outside the left/right pitch bands (starting at the bands and wrapping to the sides/back; the front between them stays empty)
                float span = 1.0 - (1.0 - smoothstep(_TapeOffsetDeg, _TapeOffsetDeg + px, abs(lat))) * step(0.0, dot(w, F));
                lineA = max(lineA, lineR * span * railVis);
                labelA = max(labelA, labelR * span * railVis);

                // ── 2 pitch tapes = bands wrapping the sphere (do not converge at the poles) ──
                // two rings offset ±_TapeOffsetDeg sideways from the vertical plane. θ on the ring = pitch angle
                // (continues over the head past 90° to the back, shown as 180 - θ behind). Not hidden by the main panel
                [unroll] for (int t = 0; t < 2; t++)
                {
                    float s = t == 0 ? -1.0 : 1.0;
                    float dx = lat - s * _TapeOffsetDeg;                         // to the band spine (°, constant width)
                    if (abs(dx) > 8.0) continue;
                    float dIn = -s * dx;                                         // inward (toward the nose) +
                    lineA = max(lineA, LineA(dx, lw * 0.5, px) * 0.2 * _TapeOpacity);   // spine
                    float e2 = round(th / 2.0) * 2.0;
                    bool major = abs(fmod(abs(e2), 10.0)) < 0.5;
                    float len = major ? 2.5 : 1.15;
                    if (dIn >= -lw * 0.5 && dIn <= len)
                        lineA = max(lineA, LineA(th - e2, major ? lw : lw * 0.6, px) * (major ? 0.31 : 0.2) * _TapeOpacity);
                    // labels (every 10°, outside). Flipped past the overhead point so they read correctly when looking back
                    float e10 = round(th / 10.0) * 10.0;
                    bool back = abs(e10) > 90.0;
                    int v = (int)(back ? (e10 > 0.0 ? 180.0 - e10 : -180.0 - e10) : e10);
                    float wl = LabelWidth(v, _LabelDeg);
                    float2 q = float2(dx - s * (0.5 + wl * 0.5), th - e10);
                    if (back) q = float2(dx + s * (0.5 + wl * 0.5), th - e10) * -1.0;
                    labelA = max(labelA, Number(q, _LabelDeg, v, px) * _TapeOpacity);
                    // current pitch pointer (square rotated 45° = diamond, dark fill + outline)
                    float r = _PointerDeg * 0.7071;
                    float dd = abs(dx) + abs(th - nE);
                    lineA = max(lineA, LineA((dd - r) * 0.7071, lw, px) * 0.62 * _TapeOpacity);
                    fill = max(fill, (1.0 - smoothstep(r - px, r, dd)) * 0.35 * _TapeOpacity);
                }

                half a = saturate(max(lineA, labelA * _LabelOpacity));
                half4 c = half4(_GaugeColor.rgb * a, a);
                half4 b = half4(0.02 * fill, 0.03 * fill, 0.05 * fill, fill);   // pointer fill
                return half4(c.rgb + b.rgb * (1.0 - c.a), c.a + b.a * (1.0 - c.a));
            }

            half4 Over(half4 top, half4 bottom)   // premultiplied compositing
            {
                return half4(top.rgb + bottom.rgb * (1.0 - top.a), top.a + bottom.a * (1.0 - top.a));
            }

            // one instrument window: premultiplied color if (lon°, lat°) is inside the rect (glass background + border + UI)
            half4 Window(TEXTURE2D_PARAM(tex, smp), float4 rect, float lonDeg, float latDeg, float shift)
            {
                float dl = lonDeg - rect.x;
                dl -= 360.0 * round(dl / 360.0);
                float2 uv = float2(dl / rect.z + 0.5, (latDeg - rect.y) / rect.w + 0.5);
                if (any(uv < 0.0) || any(uv > 1.0)) return half4(0, 0, 0, 0);
                half4 ui = SAMPLE_TEXTURE2D_LOD(tex, smp, saturate(uv + float2(shift, 0)), 0);
                float2 c = abs(uv * 2.0 - 1.0);
                half edge = smoothstep(0.965, 1.0, max(c.x, c.y)) * _WindowEdge;
                half4 glass = half4(_WindowGlass.rgb * (_WindowGlass.a + edge), saturate(_WindowGlass.a + edge * 0.5));
                return Over(half4(ui.rgb * _UiEmission, ui.a * 0.95), glass);
            }

            half4 SampleAr(int face, float2 uv)
            {
                if (face == 0) return SAMPLE_TEXTURE2D_LOD(_Ar0, hud_linear_clamp_sampler, uv, 0);
                if (face == 1) return SAMPLE_TEXTURE2D_LOD(_Ar1, hud_linear_clamp_sampler, uv, 0);
                if (face == 2) return SAMPLE_TEXTURE2D_LOD(_Ar2, hud_linear_clamp_sampler, uv, 0);
                if (face == 3) return SAMPLE_TEXTURE2D_LOD(_Ar3, hud_linear_clamp_sampler, uv, 0);
                if (face == 4) return SAMPLE_TEXTURE2D_LOD(_Ar4, hud_linear_clamp_sampler, uv, 0);
                return SAMPLE_TEXTURE2D_LOD(_Ar5, hud_linear_clamp_sampler, uv, 0);
            }

            // AR layer: direction → cube face · face coordinates (face right, face up, face forward) — same convention as CockpitDisplay.FaceRotations
            half4 ArLayer(float3 d, float shift)
            {
                float3 ad = abs(d);
                float3 l;
                int face;
                if (ad.z >= ad.x && ad.z >= ad.y)
                {
                    face = d.z >= 0.0 ? 0 : 2;
                    l = d.z >= 0.0 ? float3(d.x, d.y, d.z) : float3(-d.x, d.y, -d.z);
                }
                else if (ad.x >= ad.y)
                {
                    face = d.x >= 0.0 ? 1 : 3;
                    l = d.x >= 0.0 ? float3(-d.z, d.y, d.x) : float3(d.z, d.y, -d.x);
                }
                else
                {
                    face = d.y >= 0.0 ? 4 : 5;
                    l = d.y >= 0.0 ? float3(d.x, -d.z, d.y) : float3(d.x, d.z, -d.y);
                }
                float2 uv = 0.5 + 0.5 * (l.xy / l.z) * _ArScale + float2(shift, 0);
                half4 s = SampleAr(face, saturate(uv));
                return half4(s.rgb * _UiEmission, s.a);
            }

            half4 frag(Varyings i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                float3 d = normalize(i.dirOS);
                float lon = atan2(d.x, d.z);                     // -π..π, 0 = nose
                float lat = asin(clamp(d.y, -1.0, 1.0));         // -π/2..π/2
                float t = _Time.y;

                // ── ② the monitor itself ──
                // display panels: middle band = tall rectangular panels (seams = meridians), above/below = seamless dome
                float px = max(degrees(length(fwidth(d))), 1e-4);   // angle of one pixel
                float lonDegM = degrees(lon), latDegM = degrees(lat);
                float colW = 360.0 / max(round(_Columns), 1.0);
                float cl = lonDegM - _ColumnOffsetDeg + colW * 0.5;           // panel edges = multiples of colW
                float toSeam = abs(cl - colW * round(cl / colW)) * cos(lat);   // to the nearest vertical seam (°)
                float toBand = abs(abs(latDegM) - _BandDeg);                   // to the band edge
                bool inBand = abs(latDegM) <= _BandDeg;
                // panel edges = thin, slightly floating light lines (no dark bezel · no screen effect)
                half seamA = 0.0;
                if (inBand) seamA = LineA(toSeam, _SeamDeg, px);
                seamA = max(seamA, LineA(toBand, _SeamDeg, px)) * _SeamOpacity;

                float ang = degrees(acos(clamp(d.z, -1.0, 1.0)));   // angle away from the nose

                float front = (1.0 - _Hit) * 200.0;
                float hr = (ang - front) / 14.0;                 // pow(negative) is undefined in HLSL → square manually
                half hitRing = exp(-hr * hr) * _Hit;
                half hitFlash = _Hit * _Hit * 0.25;

                half wv = frac(ang / 35.0 - t * 1.1);
                half warnA = smoothstep(0.75, 1.0, wv) * smoothstep(25.0, 70.0, ang) * _WarnWave;

                float frame = floor(t * 18.0);
                float band = floor(lat * 46.0);
                float bandHash = Hash(float2(band, frame));
                float bandOn = step(1.0 - _Glitch * 0.3, bandHash);
                float block = step(0.45, Hash(float2(floor(lon * 30.0 + bandHash * 7.0), band + frame)));
                half glitchA = bandOn * block * _Glitch * 0.55;
                half grain = (Hash(d.xy * 731.0 + frame) - 0.5) * _Glitch * 0.12;
                half3 glitchCol = lerp(_Tint.rgb, _WarnColor.rgb, Hash(float2(frame, band + 3.0)));

                half B = _HudBrightness > 0.0 ? _HudBrightness : 1.0;
                half3 rgb = _SeamColor.rgb * seamA * B + _Tint.rgb * max(grain, 0.0)
                          + _WarnColor.rgb * (hitRing * 0.9 + hitFlash + warnA * 0.7)
                          + glitchCol * glitchA;
                half a = saturate(seamA * 0.6 + hitRing * 0.35 + hitFlash * 0.5 + warnA * 0.25 + glitchA * 0.6);
                half4 col = half4(rgb, a);

                // ── ③ ④ UI (shifted sideways in glitch bands) ──
                float shift = bandOn * (Hash(float2(band, frame + 11.0)) - 0.5) * 0.06 * _Glitch;
                half uiDim = B;   // night brightness (PanoramicMonitor.uiBrightness)
                if (_GaugeOn > 0.5)
                {
                    float3 w = normalize(mul((float3x3)UNITY_MATRIX_M, d));                // world direction (relative to true horizontal)
                    float3 nose = normalize(mul((float3x3)UNITY_MATRIX_M, float3(0, 0, 1)));  // nose
                    // no heading rail inside the front main panel (fades at the panel edge; pitch bands unchanged)
                    float mainX = colW * 0.5 - abs(WrapDeg(lonDegM - _ColumnOffsetDeg)) * cos(lat);
                    float mainY = _BandDeg - abs(latDegM);
                    float inMain = smoothstep(-px, px, min(mainX, mainY));
                    half4 ga = Gauges(w, nose, px, 1.0 - inMain * step(0.5, _HideOnMainPanel)) * (1.0 - glitchA * 0.7);
                    ga.rgb *= _UiEmission * uiDim;
                    col = Over(ga, col);
                }
                if (_WindowsOn > 0.5)
                {
                    float lonDeg = degrees(lon), latDeg = degrees(lat);
                    half4 w = Window(TEXTURE2D_ARGS(_PanelC, hud_linear_clamp_sampler), _RectC, lonDeg, latDeg, shift) * _WindowMask.x;
                    w = Over(w, Window(TEXTURE2D_ARGS(_PanelL, hud_linear_clamp_sampler), _RectL, lonDeg, latDeg, shift) * _WindowMask.y);
                    w = Over(w, Window(TEXTURE2D_ARGS(_PanelR, hud_linear_clamp_sampler), _RectR, lonDeg, latDeg, shift) * _WindowMask.z);
                    w.rgb *= uiDim;
                    col = Over(w, col);
                }
                if (_ArOn > 0.5)
                {
                    half4 ar = ArLayer(d, shift);
                    ar.rgb *= uiDim;
                    col = Over(ar, col);
                }
                return col;
            }
            ENDHLSL
        }
    }
    Fallback Off
}
