// UI on the all-around monitor — bends a flat World Space canvas onto a sphere centered on the pilot's eye.
// Same features as UI/Default (color · texture · RectMask2D clipping · alpha clip), only the vertices move onto the sphere.
//
//   Eye position: global _MonitorEye (xyz = world position, valid when w = 1) — set every frame by MonitorUiCanvas
//   Distance to the canvas origin = sphere radius. Canvas point (x, y) maps to the direction rotated x/R · y/R radians from the origin (arc length preserved)
//   → the canvas bends as if "printed" on the monitor surface. Large images must be subdivided by MonitorCurveMesh for a smooth curve.
//   Global _MonitorUiFlat = 1 gives a flat preview (Tools > Monitor UI > Flat Preview)
//
// Clipping (RectMask2D) is computed in flat coordinates before bending → masks still line up.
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
            float _HudBrightness;   // global (PanoramicMonitor.uiBrightness, night brightness) — 1 if 0 (unset)

            // flat point in object (canvas) space → point on the eye-centered sphere
            float3 Curve(float3 q)
            {
                float amount = _Curve * (1.0 - saturate(_MonitorUiFlat)) * step(0.5, _MonitorEye.w);
                if (amount <= 0.0) return q;
                float3 eye = mul(unity_WorldToObject, float4(_MonitorEye.xyz, 1.0)).xyz;
                float R = length(eye);
                if (R < 1e-4) return q;
                float3 F = -eye / R;                               // eye → canvas origin
                float3 X = normalize(float3(1, 0, 0) - F * F.x);   // canvas horizontal
                float3 Y = cross(F, X);                            // canvas vertical (Unity: forward × right = up)
                float a = dot(q, X) / R, b = dot(q, Y) / R;        // arc length → angle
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
                color.rgb *= color.a;   // premultiply (Blend One OneMinusSrcAlpha)
                color.rgb *= _HudBrightness > 0.0 ? _HudBrightness : 1.0;
                return color;
            }
            ENDCG
        }
    }
}
