// 전방위 모니터 위 UI — 평면 캔버스(World Space)를 조종사 눈 중심 구면에 휘어 붙인다.
// UI/Default와 같은 기능(색 · 텍스처 · RectMask2D 클리핑 · 알파 클립)에 정점만 구면으로 옮김.
//
//   눈 위치: 전역 _MonitorEye (xyz = 월드 좌표, w = 1이면 유효) — MonitorUiCanvas가 매 프레임 넣음
//   캔버스 원점까지 거리 = 구 반경. 캔버스 위 (x, y)는 원점에서 x/R · y/R 라디안만큼 돌아간 방향으로 (호 길이 그대로)
//   → 캔버스를 모니터 면에 "인쇄"한 것처럼 휨. 큰 이미지는 MonitorCurveMesh가 잘게 쪼개 둬야 곡면이 매끈함.
//   _MonitorUiFlat 전역 = 1이면 평면 미리보기 (Tools > Monitor UI > Flat Preview)
//
// 클리핑(RectMask2D)은 휘기 전 평면 좌표로 계산 → 마스크가 그대로 맞음.
Shader "DeltaAux/MonitorUI"
{
    Properties
    {
        [PerRendererData] _MainTex ("Sprite Texture", 2D) = "white" {}
        _Color ("Tint", Color) = (1, 1, 1, 1)
        _Curve ("Curve (0 = flat, 1 = sphere)", Range(0, 1)) = 1

        _StencilComp ("Stencil Comparison", Float) = 8
        _Stencil ("Stencil ID", Float) = 0
        _StencilOp ("Stencil Operation", Float) = 0
        _StencilWriteMask ("Stencil Write Mask", Float) = 255
        _StencilReadMask ("Stencil Read Mask", Float) = 255
        _ColorMask ("Color Mask", Float) = 15
        [Toggle(UNITY_UI_ALPHACLIP)] _UseUIAlphaClip ("Use Alpha Clip", Float) = 0
    }

    SubShader
    {
        Tags { "Queue" = "Transparent" "IgnoreProjector" = "True" "RenderType" = "Transparent" "PreviewType" = "Plane" "CanUseSpriteAtlas" = "True" }

        Stencil
        {
            Ref [_Stencil]
            Comp [_StencilComp]
            Pass [_StencilOp]
            ReadMask [_StencilReadMask]
            WriteMask [_StencilWriteMask]
        }

        Cull Off
        Lighting Off
        ZWrite Off
        ZTest [unity_GUIZTestMode]
        Blend One OneMinusSrcAlpha
        ColorMask [_ColorMask]

        Pass
        {
            Name "Default"
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 2.0
            #include "UnityCG.cginc"
            #include "UnityUI.cginc"
            #pragma multi_compile_local _ UNITY_UI_CLIP_RECT
            #pragma multi_compile_local _ UNITY_UI_ALPHACLIP

            struct appdata_t
            {
                float4 vertex : POSITION;
                float4 color : COLOR;
                float2 texcoord : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct v2f
            {
                float4 vertex : SV_POSITION;
                fixed4 color : COLOR;
                float2 texcoord : TEXCOORD0;
                float4 flatPosition : TEXCOORD1;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            sampler2D _MainTex;
            fixed4 _Color;
            fixed4 _TextureSampleAdd;
            float4 _ClipRect;
            float4 _MainTex_ST;
            float _Curve;
            float4 _MonitorEye;
            float _MonitorUiFlat;
            float _HudBrightness;   // 전역 (PanoramicMonitor.uiBrightness, 야간 밝기) — 0(미설정)이면 1

            // 오브젝트(캔버스) 공간 평면 점 → 눈 중심 구면 위 점
            float3 Curve(float3 q)
            {
                float amount = _Curve * (1.0 - saturate(_MonitorUiFlat)) * step(0.5, _MonitorEye.w);
                if (amount <= 0.0) return q;
                float3 eye = mul(unity_WorldToObject, float4(_MonitorEye.xyz, 1.0)).xyz;
                float R = length(eye);
                if (R < 1e-4) return q;
                float3 F = -eye / R;                               // 눈 → 캔버스 원점
                float3 X = normalize(float3(1, 0, 0) - F * F.x);   // 캔버스 가로
                float3 Y = cross(F, X);                            // 캔버스 세로 (Unity: forward × right = up)
                float a = dot(q, X) / R, b = dot(q, Y) / R;        // 호 길이 → 각도
                float cb = cos(b);
                float3 p = eye + R * (cb * sin(a) * X + sin(b) * Y + cb * cos(a) * F);
                return lerp(q, p, amount);
            }

            v2f vert(appdata_t v)
            {
                v2f OUT;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(OUT);
                OUT.flatPosition = v.vertex;
                OUT.vertex = UnityObjectToClipPos(float4(Curve(v.vertex.xyz), 1.0));
                OUT.texcoord = TRANSFORM_TEX(v.texcoord, _MainTex);
                OUT.color = v.color * _Color;
                return OUT;
            }

            fixed4 frag(v2f IN) : SV_Target
            {
                half4 color = (tex2D(_MainTex, IN.texcoord) + _TextureSampleAdd) * IN.color;
                #ifdef UNITY_UI_CLIP_RECT
                color.a *= UnityGet2DClipping(IN.flatPosition.xy, _ClipRect);
                #endif
                #ifdef UNITY_UI_ALPHACLIP
                clip(color.a - 0.001);
                #endif
                color.rgb *= color.a;   // 프리멀티플라이 (Blend One OneMinusSrcAlpha)
                color.rgb *= _HudBrightness > 0.0 ? _HudBrightness : 1.0;
                return color;
            }
            ENDCG
        }
    }
}
