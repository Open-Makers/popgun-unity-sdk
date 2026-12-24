Shader "Popgun/SpaceSkybox"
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
            "Queue" = "Background"
            "RenderType" = "Background"
            "PreviewType" = "Skybox"
        }
        Cull Off
        ZWrite Off

        Pass
        {
            Name "SpaceSkybox"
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
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 viewDirWS  : TEXCOORD0;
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
                float n000 = Hash31(i + float3(0.0, 0.0, 0.0));
                float n100 = Hash31(i + float3(1.0, 0.0, 0.0));
                float n010 = Hash31(i + float3(0.0, 1.0, 0.0));
                float n110 = Hash31(i + float3(1.0, 1.0, 0.0));
                float n001 = Hash31(i + float3(0.0, 0.0, 1.0));
                float n101 = Hash31(i + float3(1.0, 0.0, 1.0));
                float n011 = Hash31(i + float3(0.0, 1.0, 1.0));
                float n111 = Hash31(i + float3(1.0, 1.0, 1.0));
                float nx00 = lerp(n000, n100, f.x);
                float nx10 = lerp(n010, n110, f.x);
                float nx01 = lerp(n001, n101, f.x);
                float nx11 = lerp(n011, n111, f.x);
                float nxy0 = lerp(nx00, nx10, f.y);
                float nxy1 = lerp(nx01, nx11, f.y);
                return lerp(nxy0, nxy1, f.z);
            }

            float Fbm(float3 p)
            {
                float v = 0.0;
                float a = 0.52;
                [unroll]
                for (int i = 0; i < 5; i++)
                {
                    v += a * Noise3(p);
                    p = p * 2.05 + float3(13.7, 7.3, 19.1);
                    a *= 0.48;
                }
                return v;
            }

            float3 StarLayer(float3 dir, float scale, float threshold, float brightness)
            {
                float3 cell = floor(dir * scale);
                float3 localPos = frac(dir * scale) - 0.5;
                float h = Hash31(cell);
                if (h < threshold)
                {
                    return float3(0.0, 0.0, 0.0);
                }
                float3 jitter = float3(
                    Hash31(cell + 11.3),
                    Hash31(cell + 27.9),
                    Hash31(cell + 43.1)) - 0.5;
                float d = length(localPos - jitter * 0.55);
                float core = smoothstep(0.24, 0.0, d);
                float twinkle = 0.85 + 0.15 * sin(_Time.y * (1.2 + frac(h * 17.3) * 2.6) + h * 62.8);
                float temp = frac(h * 91.7);
                float3 col = lerp(float3(0.66, 0.77, 1.0), float3(0.85, 0.93, 1.0), smoothstep(0.0, 0.5, temp));
                col = lerp(col, float3(1.0, 0.87, 0.67), smoothstep(0.55, 1.0, temp));
                return col * pow(max(core, 0.0), 2.6) * brightness * twinkle;
            }

            Varyings vert(Attributes input)
            {
                Varyings o;
                o.positionCS = TransformObjectToHClip(input.positionOS.xyz);
                o.viewDirWS = input.positionOS.xyz;
                return o;
            }

            half4 frag(Varyings input) : SV_Target
            {
                float3 dir = normalize(input.viewDirWS);
                float3 sdir = normalize(_SunDir.xyz);

                float3 col = lerp(float3(0.002, 0.003, 0.010), float3(0.006, 0.006, 0.018), 0.5 + 0.5 * dir.y);
                float bandDot = dot(dir, normalize(float3(0.22, 0.82, -0.52)));
                float band = exp(-(bandDot * bandDot) * 8.0);
                col += float3(0.007, 0.009, 0.022) * band;

                float3 sampleDir = float3(dir.x, dir.y, -dir.z);
                float3 warp = float3(
                    Fbm(sampleDir * 2.4 + 3.1),
                    Fbm(sampleDir * 2.4 + 9.4),
                    Fbm(sampleDir * 2.4 + 15.7));
                float n1 = Fbm(sampleDir * 2.2 + warp * 0.9);
                float n2 = Fbm(sampleDir * 3.1 - warp * 0.8 + float3(5.2, 2.8, 7.6));

                float maskViolet = smoothstep(0.50, 0.86, n1) * smoothstep(-0.25, 0.60, -dir.x * 0.65 + dir.y * 0.75);
                float maskTeal = smoothstep(0.52, 0.88, n2) * smoothstep(-0.25, 0.68, dir.x * 0.60 - dir.y * 0.55);

                float centerCalm = 1.0 - 0.55 * smoothstep(0.92, 0.996, max(0.0, dir.z));
                col += lerp(float3(0.11, 0.03, 0.18), float3(0.28, 0.07, 0.24), smoothstep(0.56, 0.86, n1)) * maskViolet * 0.24 * centerCalm;
                col += lerp(float3(0.02, 0.10, 0.15), float3(0.06, 0.22, 0.28), smoothstep(0.58, 0.88, n2)) * maskTeal * 0.20 * centerCalm;

                col += StarLayer(dir, 95.0, 0.980, 2.4);
                col += StarLayer(dir, 175.0, 0.968, 1.35);
                col += StarLayer(dir, 310.0, 0.958, 0.60);

                float sd = max(0.0, dot(dir, sdir));
                float angle = acos(clamp(sd, -1.0, 1.0));
                float disc = smoothstep(0.020, 0.010, angle);
                float innerCorona = exp(-angle * 20.0) * 1.85;
                float outerCorona = exp(-angle * 5.2) * 0.24;
                float3 sunCol = float3(1.0, 0.97, 0.86) * disc * 7.5
                    + float3(1.0, 0.72, 0.36) * innerCorona
                    + float3(0.92, 0.44, 0.18) * outerCorona;

                float3 sunRight = normalize(cross(float3(0.0, 1.0, 0.0), sdir));
                float3 sunUp = cross(sdir, sunRight);
                float sx = dot(dir - sdir * sd, sunRight);
                float sy = dot(dir - sdir * sd, sunUp);
                float flare = exp(-abs(sy) * 120.0) * exp(-abs(sx) * 8.0) * smoothstep(0.78, 0.98, sd);
                sunCol += float3(1.0, 0.85, 0.60) * flare * 0.65;

                return half4(col + sunCol, 1.0);
            }
            ENDHLSL
        }
    }
    FallBack Off
}
