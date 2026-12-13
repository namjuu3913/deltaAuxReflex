// 위협 영역 껍질 (ThreatZones) — SAM · SPAA · MANPADS 반구, SAM 미사일 탐색기 원뿔.
//   안은 비우고 껍질 면만 색: 정면 _Alpha, 가장자리(비스듬히 보이는 곳) _RimAlpha, 위도 · 경도 격자, 띠(_BandAt: 반구 = 지면 0, 원뿔 = 끝 1).
//   겹침: 면 채움(Fill 패스)은 스텐실로 픽셀당 한 겹만 → 반구가 여러 개 겹치거나 앞 · 뒤 면이 겹쳐도 진해지지 않음.
//         격자 · 띠(Lines 패스)는 스텐실 없이 → 겹친 영역 안에서도 각 반구의 경계가 보임.
//   ZTest LEqual (지형 뒤는 가려짐), Cull Off (안에서도 보임), ZWrite Off.
//   카메라 far보다 먼 정점은 같은 방향 far × 0.95로 당김 → 렌더 거리보다 큰 반구도 잘리지 않고 방향 그대로 보임.
//   _Color.a = 깜빡임 (락온) 배율. VR single-pass instanced 지원. Resources에 있어 빌드에서도 Shader.Find로 찾음.
Shader "DeltaAux/ThreatShell"
{
    Properties
    {
        _Color ("Color", Color) = (1, 0.9, 0.15, 1)
        _Alpha ("Face Alpha", Range(0, 1)) = 0.06
        _RimAlpha ("Rim Alpha", Range(0, 1)) = 0.3
        _GridAlpha ("Grid Alpha", Range(0, 1)) = 0.12
        _Grid ("Grid (lon, lat)", Vector) = (16, 6, 0, 0)
        _BandAt ("Band v (0 dome base, 1 cone end)", Float) = 0
        _BandAlpha ("Band Alpha", Range(0, 1)) = 0.55
    }

    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" "RenderType" = "Transparent" "Queue" = "Transparent-50" "IgnoreProjector" = "True" }

        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

        CBUFFER_START(UnityPerMaterial)
            half4 _Color;
            half _Alpha, _RimAlpha, _GridAlpha, _BandAlpha;
            float _BandAt;
            float4 _Grid;
        CBUFFER_END

        struct Attributes
        {
            float4 positionOS : POSITION;
            float3 normalOS : NORMAL;
            float2 uv : TEXCOORD0;
            UNITY_VERTEX_INPUT_INSTANCE_ID
        };

        struct Varyings
        {
            float4 positionCS : SV_POSITION;
            float3 normalWS : TEXCOORD0;
            float3 viewWS : TEXCOORD1;
            float2 uv : TEXCOORD2;
            UNITY_VERTEX_OUTPUT_STEREO
        };

        Varyings vert(Attributes v)
        {
            Varyings o = (Varyings)0;
            UNITY_SETUP_INSTANCE_ID(v);
            UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
            float3 wp = TransformObjectToWorld(v.positionOS.xyz);
            float3 rel = wp - _WorldSpaceCameraPos;
            float d = length(rel), maxD = _ProjectionParams.z * 0.95;
            if (d > maxD) wp = _WorldSpaceCameraPos + rel * (maxD / d);
            o.positionCS = TransformWorldToHClip(wp);
            o.normalWS = TransformObjectToWorldNormal(v.normalOS);
            o.viewWS = _WorldSpaceCameraPos - wp;
            o.uv = v.uv;
            return o;
        }

        /// 격자 + 띠 세기 (0..1)
        float LineMask(float2 uv, out float band)
        {
            float2 gu = uv * _Grid.xy;
            float2 g = abs(frac(gu - 0.5) - 0.5) / max(fwidth(gu), 1e-5);
            float grid = 1.0 - min(min(g.x, g.y), 1.0);
            float bw = max(fwidth(uv.y) * 2.5, 0.012);
            band = 1.0 - saturate(abs(uv.y - _BandAt) / bw);
            return grid;
        }
        ENDHLSL

        // 면 채움: 스텐실 비트 128이 아직 없는 픽셀에만 → 모든 껍질 합쳐 한 겹
        Pass
        {
            Name "ThreatShellFill"
            Tags { "LightMode" = "UniversalForward" }
            Blend SrcAlpha OneMinusSrcAlpha
            ZWrite Off
            ZTest LEqual
            Cull Off
            Stencil { Ref 128 ReadMask 128 WriteMask 128 Comp NotEqual Pass Replace }

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.5
            #pragma multi_compile_instancing

            half4 frag(Varyings i) : SV_Target
            {
                float ndv = abs(dot(normalize(i.normalWS), normalize(i.viewWS)));
                float rim = pow(saturate(1.0 - ndv), 3.0);
                float a = lerp(_Alpha, _RimAlpha, rim);
                clip(a - 0.002);
                return half4(_Color.rgb, saturate(a) * _Color.a);
            }
            ENDHLSL
        }

        // 격자 · 띠: 스텐실 없이 (겹쳐도 각 껍질의 선이 보임)
        Pass
        {
            Name "ThreatShellLines"
            Tags { "LightMode" = "SRPDefaultUnlit" }
            Blend SrcAlpha OneMinusSrcAlpha
            ZWrite Off
            ZTest LEqual
            Cull Off

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.5
            #pragma multi_compile_instancing

            half4 frag(Varyings i) : SV_Target
            {
                float band;
                float grid = LineMask(i.uv, band);
                float a = max(grid * _GridAlpha, band * _BandAlpha);
                clip(a - 0.004);
                return half4(_Color.rgb, saturate(a) * _Color.a);
            }
            ENDHLSL
        }
    }
}
