Shader "Popgun/GasGiant"
{
    Properties
    {
        _SunDir ("Sun Direction", Vector) = (0.433, 0.156, 0.888, 0.0)
    }
    SubShader
    {
        Tags
        {
            "RenderPipeline" = "UniversalPipeline"
            "RenderType" = "Opaque"
            "Queue" = "Geometry"
        }
        Cull Back
        ZWrite On

        Pass
        {
            Name "GasGiant"
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            CBUFFER_START(UnityPerMaterial)
                float4 _SunDir;
            CBUFFER_END

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS   : NORMAL;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 localPos   : TEXCOORD0;
                float3 normalWS   : TEXCOORD1;
                float3 positionWS : TEXCOORD2;
            };

            float Hash31(float3 p)
            {
                p = frac(p * 0.1031);
                p += dot(p, p.yzx + 33.33);
                return frac((p.x + p.y) * p.z);
            }

            float Noise3(float3 p)
            {
                float3 i = floor(p);
                float3 f = frac(p);
                f = f * f * (3.0 - 2.0 * f);
                float n000 = Hash31(i);
                float n100 = Hash31(i + float3(1.0, 0.0, 0.0));
                float n010 = Hash31(i + float3(0.0, 1.0, 0.0));
                float n110 = Hash31(i + float3(1.0, 1.0, 0.0));
                float n001 = Hash31(i + float3(0.0, 0.0, 1.0));
                float n101 = Hash31(i + float3(1.0, 0.0, 1.0));
                float n011 = Hash31(i + float3(0.0, 1.0, 1.0));
                float n111 = Hash31(i + float3(1.0, 1.0, 1.0));
                return lerp(
                    lerp(lerp(n000, n100, f.x), lerp(n010, n110, f.x), f.y),
                    lerp(lerp(n001, n101, f.x), lerp(n011, n111, f.x), f.y),
                    f.z);
            }

            float Fbm(float3 p)
            {
                float v = 0.0;
                float a = 0.5;
                [unroll]
                for (int i = 0; i < 4; i++)
                {
                    v += a * Noise3(p);
                    p = p * 2.1 + float3(5.3, 1.9, 8.7);
                    a *= 0.5;
                }
                return v;
            }

            Varyings vert(Attributes input)
            {
                Varyings o;
                o.positionWS = TransformObjectToWorld(input.positionOS.xyz);
                o.positionCS = TransformWorldToHClip(o.positionWS);
                o.localPos = normalize(input.positionOS.xyz);
                o.normalWS = TransformObjectToWorldNormal(input.normalOS);
                return o;
            }

            half4 frag(Varyings input) : SV_Target
            {
                float3 p = normalize(input.localPos);
                float3 sdir = normalize(_SunDir.xyz);
                float spin = _Time.y * 0.008;
                float cs = cos(spin);
                float sn = sin(spin);
                float3 sp = float3(p.x * cs - p.z * sn, p.y, -p.x * sn - p.z * cs);

                float w1 = Fbm(sp * float3(2.5, 6.0, 2.5));
                float w2 = Fbm(sp * float3(6.5, 14.0, 6.5) + w1 * 1.4);
                float lat = sp.y + (w1 - 0.5) * 0.16 + (w2 - 0.5) * 0.05;

                float b1 = 0.5 + 0.5 * sin(lat * 20.0 + w1 * 2.2);
                float b2 = 0.5 + 0.5 * sin(lat * 42.0 - w2 * 3.0);

                float3 cDeep = float3(0.31, 0.27, 0.43);
                float3 cMauve = float3(0.53, 0.39, 0.45);
                float3 cOchre = float3(0.72, 0.49, 0.41);
                float3 cCream = float3(0.87, 0.76, 0.64);

                float3 albedo = lerp(cDeep, cMauve, smoothstep(0.15, 0.65, b1));
                albedo = lerp(albedo, cOchre, smoothstep(0.45, 0.85, b2));
                albedo = lerp(albedo, cCream, smoothstep(0.72, 0.96, b1 * 0.6 + b2 * 0.4));

                float2 stormUv = float2(atan2(sp.x, sp.z) - 0.55, sp.y + 0.22);
                float stormD = length(float2(stormUv.x * 2.4, stormUv.y * 5.2));
                float storm = smoothstep(0.42, 0.08, stormD);
                float swirl = 0.5 + 0.5 * sin(stormD * 18.0 + w2 * 4.0);
                albedo = lerp(albedo, lerp(float3(0.82, 0.42, 0.30), float3(0.95, 0.76, 0.58), swirl), storm * 0.85);

                float3 normWS = normalize(input.normalWS);
                float ndl = dot(normWS, sdir);
                float lit = smoothstep(-0.18, 0.38, ndl);
                float3 night = float3(0.035, 0.047, 0.102) + albedo * 0.07;
                float3 color = lerp(night, albedo * float3(1.06, 1.0, 0.92), lit);

                float3 viewWS = GetWorldSpaceNormalizeViewDir(input.positionWS);
                float fresnel = pow(1.0 - saturate(dot(normWS, viewWS)), 3.4);
                float sunRim = smoothstep(-0.25, 0.55, ndl);
                color += lerp(float3(0.45, 0.68, 0.95), float3(1.0, 0.95, 0.84), sunRim) * fresnel * (0.22 + 0.95 * sunRim);

                return half4(color, 1.0);
            }
            ENDHLSL
        }
    }
    FallBack Off
}
