// 랩 콘솔 3D 홀로그램 (HoloTacticalMap) — 반투명 발광(가산 혼합 · Unlit).
//   색 = 정점 색 × _Color, 알파는 밝기로 (Blend One One → 겹칠수록 밝아지는 홀로그램)
//   ZWrite Off · Cull Off: 격자 뒷면도 은은하게 보임. VR single-pass instanced 지원.
//   선(MeshTopology.Lines) · 삼각형 모두 같은 재질로 그림.
Shader "DeltaAux/HoloAdditive"
{
    Properties
    {
        _Color ("Color", Color) = (0, 0.66, 1, 1)
        _Intensity ("Intensity", Range(0, 8)) = 1.6
    }

    SubShader
    {
        Tags { "Queue" = "Transparent+10" "RenderType" = "Transparent" "IgnoreProjector" = "True" "PreviewType" = "Sphere" }
        Blend One One
        ZWrite Off
        ZTest LEqual
        Cull Off

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #include "UnityCG.cginc"

            fixed4 _Color;
            half _Intensity;

            struct appdata
            {
                float4 vertex : POSITION;
                fixed4 color : COLOR;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                fixed4 color : COLOR;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            v2f vert(appdata v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(v2f, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.pos = UnityObjectToClipPos(v.vertex);
                o.color = v.color;
                return o;
            }

            fixed4 frag(v2f i) : SV_Target
            {
                half4 c = i.color * _Color;
                return half4(c.rgb * c.a * _Intensity, 0);
            }
            ENDCG
        }
    }
    Fallback Off
}
