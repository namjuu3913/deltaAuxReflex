// Threat zone shells (ThreatZones) — SAM · SPAA · MANPADS hemispheres, SAM missile seeker cones.
//   Hollow inside, only the shell surface is colored: _Alpha facing, _RimAlpha at grazing edges, lat/long grid, band (_BandAt: hemisphere = ground 0, cone = tip 1).
//   Overlap: the surface fill (Fill pass) uses the stencil for one layer per pixel → overlapping hemispheres or front/back faces do not get darker.
//         The grid and band (Lines pass) skip the stencil → each hemisphere's boundary stays visible inside overlaps.
//   ZTest LEqual (hidden behind terrain), Cull Off (visible from inside), ZWrite Off.
//   Vertices beyond the camera far plane are pulled to far × 0.95 along the same direction → hemispheres larger than render distance are not clipped and keep their direction.
//   _Color.a = blink (lock-on) multiplier. Supports VR single-pass instanced. Lives in Resources so Shader.Find works in builds.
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

        /// grid + band intensity (0..1)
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

        // surface fill: only on pixels without stencil bit 128 yet → one layer across all shells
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

        // grid · band: no stencil (each shell's lines stay visible when overlapping)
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
