// 전술 지형 (Terrain 레이어) — Godot main.tscn 지형 셰이더와 같은 모양: 실제 텍스처 대신
//   어두운 회색(골짜기 0.22 → 능선 0.42, 고도 비율) + 20 m 월드 격자 + 10 m 등고선, 선은 어둡게 + 푸른 발광.
//   격자는 실제 좌표(지금 좌표 + _FloatingOriginOffset) → 월드를 옮겨도 무늬가 튀지 않음.
//   Unity Terrain.materialTemplate용 (drawInstanced 끔 상태에서 패치 메시를 그대로 그림). DepthOnly 패스 포함.
Shader "DeltaAux/TacticalTerrain"
{
    Properties
    {
        _HeightLo ("Height Low (world y)", Float) = 0
        _HeightHi ("Height High (world y)", Float) = 300
        _GridSize ("Grid (m)", Float) = 20
        _ContourStep ("Contour (m)", Float) = 10
        _GlowColor ("Glow Color", Color) = (0.45, 0.62, 1, 1)
        _GridGlow ("Grid Glow", Float) = 0.35
        _ContourGlow ("Contour Glow", Float) = 0.2
        _Light ("Light (world dir)", Vector) = (0.3, 1, 0.6, 0)
    }

    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" "RenderType" = "Opaque" "Queue" = "Geometry-100" }

        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        CBUFFER_START(UnityPerMaterial)
            float _HeightLo, _HeightHi, _GridSize, _ContourStep, _GridGlow, _ContourGlow;
            half4 _GlowColor;
            float4 _Light;
        CBUFFER_END
        float4 _FloatingOriginOffset;
        ENDHLSL

        Pass
        {
            Name "TacticalTerrain"
            Tags { "LightMode" = "UniversalForward" }
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.5
            #pragma multi_compile_instancing

            struct Attributes { float4 positionOS : POSITION; float3 normalOS : NORMAL; UNITY_VERTEX_INPUT_INSTANCE_ID };
            struct Varyings { float4 positionCS : SV_POSITION; float3 posWS : TEXCOORD0; float3 normalWS : TEXCOORD1; UNITY_VERTEX_OUTPUT_STEREO };

            Varyings vert(Attributes v)
            {
                Varyings o = (Varyings)0;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.posWS = TransformObjectToWorld(v.positionOS.xyz);
                o.positionCS = TransformWorldToHClip(o.posWS);
                o.normalWS = TransformObjectToWorldNormal(v.normalOS);
                return o;
            }

            half4 frag(Varyings i) : SV_Target
            {
                float3 p = i.posWS + _FloatingOriginOffset.xyz;
                float hf = saturate((i.posWS.y - _HeightLo) / max(_HeightHi - _HeightLo, 1.0));
                float3 baseC = lerp(float3(0.22, 0.23, 0.25), float3(0.42, 0.44, 0.46), hf);
                float ndl = saturate(dot(normalize(i.normalWS), normalize(_Light.xyz)));
                baseC *= 0.55 + 0.45 * ndl;

                float2 gu = p.xz / _GridSize;
                float2 g = abs(frac(gu - 0.5) - 0.5) / max(fwidth(gu), 1e-5);
                float gridWire = 1.0 - min(min(g.x, g.y), 1.0);
                float cu = p.y / _ContourStep;
                float c = abs(frac(cu - 0.5) - 0.5) / max(fwidth(cu), 1e-5);
                float contourWire = 1.0 - min(c, 1.0);
                float wire = max(gridWire, contourWire);

                float3 col = lerp(baseC, 0.0, wire * 0.6);
                col += _GlowColor.rgb * (gridWire * _GridGlow + contourWire * _ContourGlow);
                return half4(col, 1);
            }
            ENDHLSL
        }

        Pass
        {
            Name "DepthOnly"
            Tags { "LightMode" = "DepthOnly" }
            ZWrite On
            ColorMask R
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            struct Attributes { float4 positionOS : POSITION; UNITY_VERTEX_INPUT_INSTANCE_ID };
            struct Varyings { float4 positionCS : SV_POSITION; UNITY_VERTEX_OUTPUT_STEREO };
            Varyings vert(Attributes v)
            {
                Varyings o = (Varyings)0;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.positionCS = TransformObjectToHClip(v.positionOS.xyz);
                return o;
            }
            half frag(Varyings i) : SV_Target { return 0; }
            ENDHLSL
        }
    }
}
