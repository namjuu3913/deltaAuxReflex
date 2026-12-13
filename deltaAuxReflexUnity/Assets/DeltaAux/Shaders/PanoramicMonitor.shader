// 360° 전방위 모니터 — 조종사를 감싸는 구의 안쪽 면. 모든 UI는 이 화면 위에만 뜬다.
// 눈이 구 안에 있어 시선마다 면을 정확히 한 번 지나므로 Cull Off = 안쪽 면만 그리는 것과 같음 (감김 방향과 무관).
// 기체 기준 방향은 오브젝트 공간 (구가 콕핏과 함께 돌므로 +Z = 기수, +Y = 기체 위).
//
// 층 (아래 → 위, 프리멀티플라이 합성):
//   ① 바깥 전장 (투과)
//   ② 디스플레이 면: 가운데 띠는 세로로 긴 직사각형 패널(_Columns장, 위아래 ±_BandDeg)이 둘러싸고
//      띠 위 · 아래는 이음매 없는 반구 (돔). 화면 효과 없음 — 패널 경계에 가는 빛 선만. 터널비전 암전 · 피격 파동 · 경고 파동 · 글리치
//   ②' 각도계 (기존 HUD 스타일 그대로, 모니터 위에 월드 기준으로):
//      헤딩 레일 1줄 — 이중 선 + 기울어진 눈금(5°) + 글자(10°, N E S W), 늘 실제 수평에 고정, 좌우 피치 밴드 바깥쪽 (밴드 사이 앞쪽은 비움)
//      피치 테이프 2줄 — 기수 좌우 _TapeOffsetDeg에 구를 두르는 밴드(극점에서 모이지 않음): 척추 + 안쪽 눈금(2° · 10°)
//                       + 글자(10°), 머리 위를 넘어 등 뒤까지 이어짐, 늘 실제 수직 + 현재 피치 포인터(마름모)
//      정면 메인 패널 안에는 헤딩 레일 없음 (_HideOnMainPanel, 피치 밴드는 보임). 색은 모두 흰색
//   ③ 계기 창 (_PanelC/_PanelL/_PanelR — 각도 사각형 _RectC/L/R = 중심 yaw, 중심 pitch, 가로°, 세로°; _WindowMask로 창별 켬)
//      기본: 좌 · 우 창만. 중앙 HUD는 ④ AR 앞면에 실제 각도 1:1로 그림
//   ④ AR 층 (_Ar0.._Ar5 — 기체 고정 큐브 6면을 찍은 텍스처, 방향으로 샘플 → 중앙 HUD · 표적 마커가 실제 방향에)
//
// 스크립트가 움직이는 파라미터:
//   _Hit       0..1  피격 파동 — 1에서 0으로 줄며 기수 → 뒤쪽으로 빨간 고리 + 순간 번쩍
//   _Glitch    0..1  노이즈 · 글리치 띠 (피격 순간 · 패닉 지속) — UI도 띠마다 옆으로 밀림
//   _WarnWave  0..1  외곽 경고 테두리 파동 (패닉)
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
            float _HudBrightness;   // 전역 (PanoramicMonitor.uiBrightness) — 0(미설정)이면 1   // 인라인 샘플러 (텍스처 9장이 한 샘플러 공유)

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

            // 선 하나의 덮임 (dist, 폭, 픽셀 크기 모두 °)
            float LineA(float dist, float width, float px)
            {
                return 1.0 - smoothstep(width * 0.5 - px * 0.5, width * 0.5 + px, abs(dist));
            }

            float WrapDeg(float x) { return x - 360.0 * round(x / 360.0); }

            // 3 × 5 픽셀 글자: 0-9, 10 N, 11 E, 12 S, 13 W, 14 '-', 15 빈칸
            static const int kFont[16] = { 31599, 11415, 29671, 29647, 23497, 31183, 31215, 29257, 31727, 31695,
                                           24573, 31207, 31183, 23549, 448, 0 };

            float GlyphBit(int c, int col, int row)
            {
                if (col < 0 || col > 2 || row < 0 || row > 4) return 0.0;
                int bit = (4 - row) * 3 + (2 - col);   // row 0 = 맨 아래
                return (float)((kFont[clamp(c, 0, 15)] >> bit) & 1);
            }

            // 글자 3개짜리 라벨: q = 라벨 중심 기준 (°, x 오른쪽 · y 위), h = 글자 높이(°). 4점 슈퍼샘플로 부드럽게
            float Label3(float2 q, float h, int c0, int c1, int c2, int count, float px)
            {
                float s = h / 5.0;                       // 픽셀 한 칸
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

            // 숫자 라벨 (음수면 '-' 붙임, 0..999)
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

            // 각도계 (기존 HUD 스타일) — w = 월드 방향, nose = 기수 월드 방향, railVis = 헤딩 레일 보임(메인 패널 가림). 프리멀티플라이 색
            half4 Gauges(float3 w, float3 nose, float px, float railVis)
            {
                float H = degrees(atan2(w.x, w.z));
                float E = degrees(asin(clamp(w.y, -1.0, 1.0)));
                float cE = max(cos(radians(E)), 0.02);
                float nH = degrees(atan2(nose.x, nose.z));
                float nE = degrees(asin(clamp(nose.y, -1.0, 1.0)));
                float lw = _GaugeLineDeg;
                float lineA = 0.0, labelA = 0.0, fill = 0.0;

                // 기수 수평 방향 F와 월드 위가 이루는 세로면 기준 좌표 (피치 밴드 · 레일 끝 공용)
                float3 F = normalize(float3(nose.x, 0.0, nose.z) + float3(0.0, 0.0, 1e-5));
                float3 Rt = float3(F.z, 0.0, -F.x);                             // 오른쪽 (Unity: up × forward)
                float lat = degrees(asin(clamp(dot(w, Rt), -1.0, 1.0)));       // 세로면에서 옆으로 (°)
                float th = degrees(atan2(w.y, dot(w, F)));                      // 고리 위 각도 (-180..180)

                // ── 헤딩 레일 1줄 (월드 수평, 좌우 피치 밴드 바깥쪽) ──
                float lineR = 0.0, labelR = 0.0;
                float dN = WrapDeg(H - nH);
                float side = dN >= 0.0 ? 1.0 : -1.0;
                float g = _RailHalfDeg, hl = _HatchDeg;
                if (abs(dN) >= _RailGapDeg && abs(E) < g + hl + 1.0)
                {
                    lineR = max(lineR, max(LineA(E - g, lw, px), LineA(E + g, lw, px)) * _RailOpacity);
                    // 눈금 (5°마다, 기수 쪽으로 기울어짐 — Godot 레일과 같은 모양)
                    float lean = -0.6 * hl * side;
                    float k = 1.0 / sqrt(1.0 + 0.36);   // 기울어진 선까지 수직 거리 보정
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
                    // 글자 (10°마다, 두 선 사이)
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
                // 좌우 피치 밴드 바깥쪽만 (밴드에서 시작해 옆 · 뒤로 둘러감, 두 밴드 사이 앞쪽은 비움)
                float span = 1.0 - (1.0 - smoothstep(_TapeOffsetDeg, _TapeOffsetDeg + px, abs(lat))) * step(0.0, dot(w, F));
                lineA = max(lineA, lineR * span * railVis);
                labelA = max(labelA, labelR * span * railVis);

                // ── 피치 테이프 2줄 = 구를 두르는 밴드 (극점에서 모이지 않음) ──
                // 세로면에서 옆으로 ±_TapeOffsetDeg 떨어진 고리 두 개. 고리 위 θ = 피치 각
                // (머리 위 90°를 넘어 등 뒤까지 이어짐, 등 뒤는 180 - θ로 표시). 메인 패널에 가려지지 않음
                [unroll] for (int t = 0; t < 2; t++)
                {
                    float s = t == 0 ? -1.0 : 1.0;
                    float dx = lat - s * _TapeOffsetDeg;                         // 밴드 척추까지 (°, 폭 일정)
                    if (abs(dx) > 8.0) continue;
                    float dIn = -s * dx;                                         // 안쪽(기수 쪽) +
                    lineA = max(lineA, LineA(dx, lw * 0.5, px) * 0.2 * _TapeOpacity);   // 척추
                    float e2 = round(th / 2.0) * 2.0;
                    bool major = abs(fmod(abs(e2), 10.0)) < 0.5;
                    float len = major ? 2.5 : 1.15;
                    if (dIn >= -lw * 0.5 && dIn <= len)
                        lineA = max(lineA, LineA(th - e2, major ? lw : lw * 0.6, px) * (major ? 0.31 : 0.2) * _TapeOpacity);
                    // 글자 (10°마다, 바깥쪽). 머리 위를 넘은 쪽은 뒤돌아 봤을 때 바로 읽히게 뒤집음
                    float e10 = round(th / 10.0) * 10.0;
                    bool back = abs(e10) > 90.0;
                    int v = (int)(back ? (e10 > 0.0 ? 180.0 - e10 : -180.0 - e10) : e10);
                    float wl = LabelWidth(v, _LabelDeg);
                    float2 q = float2(dx - s * (0.5 + wl * 0.5), th - e10);
                    if (back) q = float2(dx + s * (0.5 + wl * 0.5), th - e10) * -1.0;
                    labelA = max(labelA, Number(q, _LabelDeg, v, px) * _TapeOpacity);
                    // 현재 피치 포인터 (45° 돌린 사각형 = 마름모, 어두운 바탕 + 테두리)
                    float r = _PointerDeg * 0.7071;
                    float dd = abs(dx) + abs(th - nE);
                    lineA = max(lineA, LineA((dd - r) * 0.7071, lw, px) * 0.62 * _TapeOpacity);
                    fill = max(fill, (1.0 - smoothstep(r - px, r, dd)) * 0.35 * _TapeOpacity);
                }

                half a = saturate(max(lineA, labelA * _LabelOpacity));
                half4 c = half4(_GaugeColor.rgb * a, a);
                half4 b = half4(0.02 * fill, 0.03 * fill, 0.05 * fill, fill);   // 포인터 바탕
                return half4(c.rgb + b.rgb * (1.0 - c.a), c.a + b.a * (1.0 - c.a));
            }

            half4 Over(half4 top, half4 bottom)   // 프리멀티플라이 합성
            {
                return half4(top.rgb + bottom.rgb * (1.0 - top.a), top.a + bottom.a * (1.0 - top.a));
            }

            // 계기 창 하나: (경도°, 위도°)가 사각형 안이면 프리멀티플라이 색 (유리 바탕 + 테두리 + UI)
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

            // AR 층: 방향 → 큐브 면 · 면 좌표 (면 오른쪽, 면 위, 면 앞) — CockpitDisplay.FaceRotations와 같은 규약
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
                float lon = atan2(d.x, d.z);                     // -π..π, 0 = 기수
                float lat = asin(clamp(d.y, -1.0, 1.0));         // -π/2..π/2
                float t = _Time.y;

                // ── ② 모니터 자체 ──
                // 디스플레이 패널: 가운데 띠 = 세로 직사각형 패널(이음매 = 자오선), 띠 위아래 = 이음매 없는 돔
                float px = max(degrees(length(fwidth(d))), 1e-4);   // 픽셀 하나의 각도
                float lonDegM = degrees(lon), latDegM = degrees(lat);
                float colW = 360.0 / max(round(_Columns), 1.0);
                float cl = lonDegM - _ColumnOffsetDeg + colW * 0.5;           // 패널 경계 = colW의 배수
                float toSeam = abs(cl - colW * round(cl / colW)) * cos(lat);   // 가장 가까운 세로 이음매까지 (°)
                float toBand = abs(abs(latDegM) - _BandDeg);                   // 띠 가장자리까지
                bool inBand = abs(latDegM) <= _BandDeg;
                // 패널 경계 = 살짝 떠 있는 가는 빛 선 (어두운 베젤 · 화면 효과 없음)
                half seamA = 0.0;
                if (inBand) seamA = LineA(toSeam, _SeamDeg, px);
                seamA = max(seamA, LineA(toBand, _SeamDeg, px)) * _SeamOpacity;

                float ang = degrees(acos(clamp(d.z, -1.0, 1.0)));   // 기수에서 떨어진 각도

                float front = (1.0 - _Hit) * 200.0;
                float hr = (ang - front) / 14.0;                 // pow(음수)는 HLSL에서 정의 안 됨 → 직접 제곱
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

                // ── ③ ④ UI (글리치 띠에서는 옆으로 밀림) ──
                float shift = bandOn * (Hash(float2(band, frame + 11.0)) - 0.5) * 0.06 * _Glitch;
                half uiDim = B;   // 야간 밝기 (PanoramicMonitor.uiBrightness)
                if (_GaugeOn > 0.5)
                {
                    float3 w = normalize(mul((float3x3)UNITY_MATRIX_M, d));                // 월드 방향 (실제 수평 기준)
                    float3 nose = normalize(mul((float3x3)UNITY_MATRIX_M, float3(0, 0, 1)));  // 기수
                    // 정면 메인 패널 안에는 헤딩 레일을 그리지 않음 (패널 경계에서 부드럽게, 피치 밴드는 그대로)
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
