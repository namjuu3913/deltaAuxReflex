// Night sky skybox — stars (procedural, twinkling) · moon · Milky Way band · horizon glow. No external textures.
// Set as RenderSettings.skybox by DeltaAux > Lighting > Night. _MoonDir matches the opposite of the moonlight (Directional Light) direction.
Shader "DeltaAux/NightSky"
{
    Properties
    {
        _ZenithColor ("Zenith", Color) = (0.004, 0.006, 0.016, 1)
        _HorizonColor ("Horizon Glow", Color) = (0.03, 0.045, 0.08, 1)
        _GroundColor ("Below Horizon", Color) = (0.006, 0.007, 0.01, 1)
        _HorizonSharpness ("Horizon Sharpness", Range(1, 30)) = 7
        _StarDensity ("Star Density (cells)", Float) = 220
        _StarAmount ("Star Amount", Range(0, 1)) = 0.12
        _StarBrightness ("Star Brightness", Range(0, 10)) = 2.2
        _StarSize ("Star Size", Range(0.02, 0.5)) = 0.14
        _Twinkle ("Twinkle", Range(0, 1)) = 0.35
        _MilkyWay ("Milky Way", Range(0, 1)) = 0.35
        _MilkyWayTilt ("Milky Way Tilt (°)", Range(-90, 90)) = 35
        _MoonDir ("Moon Direction (world)", Vector) = (0.35, 0.45, 0.82, 0)
        _MoonColor ("Moon Color", Color) = (0.85, 0.9, 1, 1)
        _MoonSize ("Moon Size (°)", Range(0.2, 6)) = 1.6
        _MoonGlow ("Moon Glow", Range(0, 2)) = 0.35
        _Exposure ("Exposure", Range(0, 4)) = 1
    }
    SubShader
    {
        Tags { "Queue" = "Background" "RenderType" = "Background" "PreviewType" = "Skybox" }
        Cull Off ZWrite Off

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #include "UnityCG.cginc"

            half4 _ZenithColor, _HorizonColor, _GroundColor, _MoonColor;
            float _HorizonSharpness, _StarDensity, _StarAmount, _StarBrightness, _StarSize, _Twinkle;
            float _MilkyWay, _MilkyWayTilt, _MoonSize, _MoonGlow, _Exposure;
            float4 _MoonDir;

            struct appdata { float4 vertex : POSITION; UNITY_VERTEX_INPUT_INSTANCE_ID };
            struct v2f { float4 pos : SV_POSITION; float3 dir : TEXCOORD0; UNITY_VERTEX_OUTPUT_STEREO };

            v2f vert(appdata v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.pos = UnityObjectToClipPos(v.vertex);
                o.dir = v.vertex.xyz;
                return o;
            }

            float3 Hash3(float3 p)
            {
                p = frac(p * float3(443.897, 441.423, 437.195));
                p += dot(p, p.yxz + 19.19);
                return frac((p.xxy + p.yxx) * p.zyx);
            }

            float Noise(float3 p)
            {
                float3 i = floor(p), f = frac(p);
                f = f * f * (3.0 - 2.0 * f);
                float n000 = Hash3(i).x, n100 = Hash3(i + float3(1, 0, 0)).x, n010 = Hash3(i + float3(0, 1, 0)).x, n110 = Hash3(i + float3(1, 1, 0)).x;
                float n001 = Hash3(i + float3(0, 0, 1)).x, n101 = Hash3(i + float3(1, 0, 1)).x, n011 = Hash3(i + float3(0, 1, 1)).x, n111 = Hash3(i + float3(1, 1, 1)).x;
                return lerp(lerp(lerp(n000, n100, f.x), lerp(n010, n110, f.x), f.y), lerp(lerp(n001, n101, f.x), lerp(n011, n111, f.x), f.y), f.z);
            }

            // stars: split directions into 3D grid cells, one star per cell (random brightness · position)
            float Stars(float3 d, float density)
            {
                float3 p = d * density;
                float3 cell = floor(p);
                float3 h = Hash3(cell);
                if (h.x > _StarAmount) return 0.0;
                float3 c = cell + 0.25 + 0.5 * Hash3(cell + 7.1);
                float dist = length(p - c);
                float mag = pow(h.y, 3.0);                                   // bright stars are rare
                float tw = 1.0 - _Twinkle * (0.5 + 0.5 * sin(_Time.y * (2.0 + h.z * 6.0) + h.x * 50.0));
                return smoothstep(_StarSize, 0.0, dist) * (0.2 + mag * 1.8) * tw;
            }

            half4 frag(v2f i) : SV_Target
            {
                float3 d = normalize(i.dir);
                float up = d.y;

                // sky base: horizon glow → zenith
                float hz = exp(-abs(up) * _HorizonSharpness);
                half3 sky = lerp(_ZenithColor.rgb, _HorizonColor.rgb, hz);
                if (up < 0.0) sky = lerp(_GroundColor.rgb, _HorizonColor.rgb, exp(up * _HorizonSharpness * 2.0));

                // Milky Way: a band around a tilted great circle + cloud pattern
                float t = radians(_MilkyWayTilt);
                float3 n = normalize(float3(0.0, cos(t), sin(t)));
                float band = exp(-pow(dot(d, n) * 4.0, 2.0));
                float cloud = Noise(d * 6.0) * 0.6 + Noise(d * 17.0) * 0.4;
                half3 mw = half3(0.55, 0.6, 0.8) * band * cloud * _MilkyWay * 0.06;

                // stars (upper sky only, fading near the horizon) — denser inside the Milky Way
                float starA = Stars(d, _StarDensity) + Stars(d, _StarDensity * 2.3) * band * 0.8;
                starA *= smoothstep(-0.02, 0.12, up);
                half3 stars = half3(0.9, 0.93, 1.0) * starA * _StarBrightness;

                // moon
                float3 md = normalize(_MoonDir.xyz);
                float ang = degrees(acos(saturate(dot(d, md))));
                float disc = smoothstep(_MoonSize * 0.5 + 0.05, _MoonSize * 0.5 - 0.05, ang);
                float glow = exp(-ang / (_MoonSize * 6.0)) * _MoonGlow * 0.25;
                half3 moon = _MoonColor.rgb * (disc * 1.6 + glow);
                stars *= 1.0 - saturate(glow * 4.0);                        // stars near the moon are washed out

                half3 col = (sky + mw + stars * (up > 0.0 ? 1.0 : 0.0) + moon * step(0.0, up + 0.02)) * _Exposure;
                return half4(col, 1.0);
            }
            ENDCG
        }
    }
    Fallback Off
}
