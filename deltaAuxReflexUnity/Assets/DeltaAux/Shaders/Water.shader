// 물 표면 (URP, 반투명 1패스, VR Single Pass Instanced 지원).
//   · 색: 깊이(수면 ~ 물 밑 지형 거리)에 따라 얕은 색 → 깊은 색, 물가는 투명하게 + 거품
//   · 반사: 반사 프로브 / 하늘(Enviro가 갱신하는 환경광)을 프레넬로 — 비스듬히 볼수록 하늘이 비침
//   · 해 반사광(스펙큘러) + 그림자, 두 겹 노멀 맵을 흘려 물결
// 깊이 텍스처 필요 (URP 에셋 Depth Texture 켬 — PC_RPAsset은 켜져 있음). 노멀 맵은 world xz(미터)로 타일.
Shader "DeltaAux/Water"
{
    Properties
    {
        _ShallowColor ("Shallow Color", Color) = (0.20, 0.52, 0.50, 1)
        _DeepColor ("Deep Color", Color) = (0.03, 0.17, 0.22, 1)
        _DepthFade ("Depth Fade (m)", Float) = 6
        _ShoreAlpha ("Shore Transparency", Range(0, 1)) = 0.35
        _ClarityDepth ("Clarity Depth (m)", Float) = 2.5

        [Normal][NoScaleOffset] _NormalMap ("Wave Normal", 2D) = "bump" {}
        _NormalTiling ("Normal Tiling (m)", Float) = 18
        _NormalTiling2 ("Normal Tiling 2 (m)", Float) = 55
        _NormalStrength ("Normal Strength", Range(0, 2)) = 0.6
        _FarNormalFade ("Far Normal Fade (m)", Float) = 1500
        _FlowSpeed ("Flow Speed (m/s)", Float) = 0.6
        _FlowDir ("Flow Direction (xz)", Vector) = (1, 0.35, 0, 0)

        _ReflectionStrength ("Reflection Strength", Range(0, 1.5)) = 1
        _SkyTint ("Sky Fallback Tint", Color) = (0.55, 0.68, 0.82, 1)
        _Smoothness ("Smoothness", Range(0, 1)) = 0.95
        _SunSpecular ("Sun Specular", Float) = 3
        _SunSharpness ("Sun Sharpness", Float) = 400

        [NoScaleOffset] _FoamTex ("Foam Noise", 2D) = "white" {}
        _FoamColor ("Foam Color", Color) = (0.92, 0.94, 0.92, 1)
        _FoamWidth ("Foam Width (m)", Float) = 0.8
        _FoamTiling ("Foam Tiling (m)", Float) = 6
    }

    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" "RenderType" = "Transparent" "Queue" = "Transparent-100" "IgnoreProjector" = "True" }

        Pass
        {
            Name "WaterForward"
            Tags { "LightMode" = "UniversalForward" }
            Blend SrcAlpha OneMinusSrcAlpha
            ZWrite Off
            Cull Back

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.5
            #pragma multi_compile_instancing
            #pragma multi_compile_fog
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma multi_compile_fragment _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH
            #pragma multi_compile_fragment _ _REFLECTION_PROBE_BLENDING
            #pragma multi_compile_fragment _ _REFLECTION_PROBE_BOX_PROJECTION
            #pragma multi_compile _ _CLUSTER_LIGHT_LOOP

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"

            TEXTURE2D(_NormalMap); SAMPLER(sampler_NormalMap);
            TEXTURE2D(_FoamTex);   SAMPLER(sampler_FoamTex);

            CBUFFER_START(UnityPerMaterial)
                half4 _ShallowColor, _DeepColor, _SkyTint, _FoamColor;
                float _DepthFade, _ShoreAlpha, _ClarityDepth;
                float _NormalTiling, _NormalTiling2, _NormalStrength, _FarNormalFade, _FlowSpeed;
                float4 _FlowDir;
                float _ReflectionStrength, _Smoothness, _SunSpecular, _SunSharpness;
                float _FoamWidth, _FoamTiling;
            CBUFFER_END
            float4 _FloatingOriginOffset;   // 전역 (FloatingOrigin) — 월드를 옮겨도 물결 · 거품 무늬가 튀지 않게

            struct Attributes
            {
                float4 positionOS : POSITION;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                float fogFactor : TEXCOORD1;
                UNITY_VERTEX_INPUT_INSTANCE_ID
                UNITY_VERTEX_OUTPUT_STEREO
            };

            Varyings vert(Attributes v)
            {
                Varyings o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_TRANSFER_INSTANCE_ID(v, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                VertexPositionInputs p = GetVertexPositionInputs(v.positionOS.xyz);
                o.positionCS = p.positionCS;
                o.positionWS = p.positionWS;
                o.fogFactor = ComputeFogFactor(p.positionCS.z);
                return o;
            }

            half3 WaveNormal(float2 xz, float t, float strength)
            {
                float2 dir = normalize(_FlowDir.xy + 1e-4);
                float2 uv1 = xz / _NormalTiling + dir * t * _FlowSpeed / _NormalTiling;
                float2 uv2 = xz / _NormalTiling2 - float2(-dir.y, dir.x) * t * _FlowSpeed * 0.6 / _NormalTiling2;
                half3 n1 = UnpackNormal(SAMPLE_TEXTURE2D(_NormalMap, sampler_NormalMap, uv1));
                half3 n2 = UnpackNormal(SAMPLE_TEXTURE2D(_NormalMap, sampler_NormalMap, uv2));
                half2 d = (n1.xy + n2.xy) * strength;
                return normalize(half3(d.x, 1.0, d.y));   // 수평 평면: 접선 공간 xy → 월드 xz
            }

            half4 frag(Varyings i) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(i);
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);

                float3 posWS = i.positionWS;
                float3 toCam = _WorldSpaceCameraPos - posWS;
                float dist = length(toCam);
                half3 V = toCam / max(dist, 1e-4);

                // 멀리서는 물결을 줄임 (반복 무늬 · 반짝임 방지)
                float far = saturate(dist / _FarNormalFade);
                float2 patternXZ = posWS.xz + _FloatingOriginOffset.xz;
                half3 N = WaveNormal(patternXZ, _Time.y, _NormalStrength * (1.0 - 0.8 * far));

                // 물 깊이 (시선 방향 두께)
                float2 suv = GetNormalizedScreenSpaceUV(i.positionCS);
                float sceneEye = LinearEyeDepth(SampleSceneDepth(suv), _ZBufferParams);
                float surfEye = LinearEyeDepth(posWS, UNITY_MATRIX_V);
                float thick = max(sceneEye - surfEye, 0.0);

                // 본체 색: 얕은 → 깊은, 해 · 환경광으로 밝힘
                Light sun = GetMainLight(TransformWorldToShadowCoord(posWS));
                half shadow = lerp(1.0, sun.shadowAttenuation, 0.7);
                half3 ambient = SampleSH(half3(0, 1, 0));
                half3 lightCol = sun.color * (0.35 + 0.65 * saturate(sun.direction.y)) * shadow + ambient;
                half depthT = 1.0 - exp(-thick / max(_DepthFade, 0.01));
                half3 body = lerp(_ShallowColor.rgb, _DeepColor.rgb, depthT) * lightCol;

                // 반사: 프로브 (Enviro 하늘) 와 환경광 기반 하늘색 중 밝은 쪽
                half3 R = reflect(-V, N);
                R.y = abs(R.y);   // 수평선 아래로 꺾인 반사는 위로 (평면 물)
                half perceptualRough = 1.0 - _Smoothness;
                half3 probe = GlossyEnvironmentReflection(R, posWS, perceptualRough, 1.0, suv);
                half3 skyFallback = SampleSH(R) * _SkyTint.rgb * 1.6;
                half3 refl = max(probe, skyFallback) * _ReflectionStrength;

                half NdotV = saturate(dot(N, V));
                half fresnel = 0.02 + 0.98 * pow(1.0 - NdotV, 5.0);

                // 해 반사광
                half3 H = normalize(sun.direction + V);
                half spec = pow(saturate(dot(N, H)), _SunSharpness) * _SunSpecular * sun.shadowAttenuation;

                half3 col = lerp(body, refl, fresnel) + sun.color * spec;

                // 물가: 거품 + 투명
                float foamUv = 1.0 / max(_FoamTiling, 0.01);
                half foamN = SAMPLE_TEXTURE2D(_FoamTex, sampler_FoamTex, patternXZ * foamUv + _Time.y * 0.03).r;
                half foam = saturate(1.0 - thick / max(_FoamWidth, 0.01)) * smoothstep(0.35, 0.75, foamN) * (1.0 - far);
                col = lerp(col, _FoamColor.rgb * lightCol, foam);

                half clarity = saturate(thick / max(_ClarityDepth, 0.01));
                half alpha = lerp(_ShoreAlpha, 1.0, clarity);
                alpha = saturate(max(alpha, fresnel) + foam);

                col = MixFog(col, i.fogFactor);
                return half4(col, alpha);
            }
            ENDHLSL
        }
    }
    FallBack Off
}
