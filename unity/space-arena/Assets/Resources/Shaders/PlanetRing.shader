Shader "Popgun/PlanetRing"
{
    Properties
    {
        _SunDir ("Sun Direction", Vector) = (0.433, 0.156, 0.888, 0.0)
        _PlanetCenter ("Planet Center", Vector) = (0.0, 0.0, 0.0, 0.0)
        _PlanetRadius ("Planet Radius", Float) = 1487.5
    }
    SubShader
    {
        Tags
        {
            "RenderPipeline" = "UniversalPipeline"
            "RenderType" = "Transparent"
            "Queue" = "Transparent-10"
        }
        Cull Off
        ZWrite Off
        Blend SrcAlpha OneMinusSrcAlpha

        Pass
        {
            Name "PlanetRing"
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            CBUFFER_START(UnityPerMaterial)
                float4 _SunDir;
                float4 _PlanetCenter;
                float _PlanetRadius;
            CBUFFER_END

            struct Attributes
            {
                float4 positionOS : POSITION;
                float2 uv         : TEXCOORD0;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv         : TEXCOORD0;
                float3 positionWS : TEXCOORD1;
            };

            Varyings vert(Attributes input)
            {
                Varyings o;
                o.positionWS = TransformObjectToWorld(input.positionOS.xyz);
                o.positionCS = TransformWorldToHClip(o.positionWS);
                o.uv = input.uv;
                return o;
            }

            half4 frag(Varyings input) : SV_Target
            {
                float2 p = input.uv * 2.0 - 1.0;
                float r = length(p);
                clip(r - 0.62);
                clip(0.97 - r);

                float t = (r - 0.62) / (0.97 - 0.62);
                float cassini = 1.0 - smoothstep(0.35, 0.38, t) * (1.0 - smoothstep(0.44, 0.47, t)) * 0.92;
                float edgeFade = smoothstep(0.0, 0.08, t) * smoothstep(1.0, 0.90, t);

                float bands = 0.5 + 0.5 * sin(t * 74.0) * 0.55 + 0.45 * sin(t * 190.0 + 1.3);
                float3 cInner = float3(0.48, 0.45, 0.56);
                float3 cMid = float3(0.61, 0.56, 0.68);
                float3 cIcy = float3(0.85, 0.79, 0.69);
                float3 col = lerp(cInner, cMid, smoothstep(0.15, 0.65, t));
                col = lerp(col, cIcy, smoothstep(0.45, 0.92, bands));

                float3 rel = input.positionWS - _PlanetCenter.xyz;
                float3 sdir = normalize(_SunDir.xyz);
                float proj = dot(rel, sdir);
                float shadow = 1.0;
                if (proj < 0.0)
                {
                    float perpDist = length(rel - sdir * proj);
                    shadow = lerp(0.14, 1.0, smoothstep(_PlanetRadius * 0.96, _PlanetRadius * 1.04, perpDist));
                }

                float alpha = saturate(edgeFade * cassini * (0.48 + 0.34 * bands));
                return half4(col * shadow * 1.08, alpha);
            }
            ENDHLSL
        }
    }
    FallBack Off
}
