// Still, mossy pond water, its own shader (not the river / lake one).
// Look: dark, murky green-brown water that hides the bottom quickly, a dull sky reflection, floating moss and
// duckweed that gathers toward the shore (uv2.x: 0 centre, 1 shore) and drifts very slowly, matte where it floats.
// Loaded from Resources so it is always in builds.
Shader "RuntimeWorldBuilder/Pond"
{
    Properties
    {
        _ShallowColor ("Shallow water", Color) = (0.22, 0.27, 0.12, 1)
        _DeepColor ("Deep water", Color) = (0.04, 0.07, 0.03, 1)
        _Murk ("Murk depth (m): bottom hidden past this", Float) = 1.2
        _MossColor ("Moss", Color) = (0.24, 0.36, 0.08, 1)
        _DuckweedColor ("Duckweed", Color) = (0.42, 0.58, 0.14, 1)
        _MossCover ("Moss cover (0 none .. 1 full)", Range(0, 1)) = 0.45
        _MossScale ("Moss patch size (m)", Float) = 6
        _Drift ("Drift speed (m/s)", Float) = 0.03
        _Reflection ("Sky reflection", Range(0, 1)) = 0.35
        _SunSpec ("Sun glint", Float) = 0.8
    }
    SubShader
    {
        Tags { "RenderType" = "Transparent" "Queue" = "Transparent" "RenderPipeline" = "UniversalPipeline" }
        Blend SrcAlpha OneMinusSrcAlpha
        ZWrite Off

        Pass
        {
            Tags { "LightMode" = "UniversalForward" }
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_fog
            #pragma target 3.5
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareOpaqueTexture.hlsl"

            CBUFFER_START(UnityPerMaterial)
                half4 _ShallowColor, _DeepColor, _MossColor, _DuckweedColor;
                float _Murk, _MossCover, _MossScale, _Drift, _Reflection, _SunSpec;
            CBUFFER_END

            struct Attributes { float4 pos : POSITION; float2 uv2 : TEXCOORD1; };
            struct Varyings
            {
                float4 pos : SV_POSITION; float3 wpos : TEXCOORD0; float4 screen : TEXCOORD1;
                float shore : TEXCOORD2; float fog : TEXCOORD3;
            };

            // sin-free hash: stable for large world coordinates
            float Hash(float2 p)
            {
                float3 p3 = frac(float3(p.xyx) * 0.1031);
                p3 += dot(p3, p3.yzx + 33.33);
                return frac((p3.x + p3.y) * p3.z);
            }

            // smooth value noise
            float Noise(float2 p)
            {
                float2 i = floor(p), f = frac(p);
                f = f * f * (3 - 2 * f);
                return lerp(lerp(Hash(i), Hash(i + float2(1, 0)), f.x), lerp(Hash(i + float2(0, 1)), Hash(i + 1), f.x), f.y);
            }

            // three octaves: patchy clumps with ragged edges
            float Fbm(float2 p) { return Noise(p) * 0.55 + Noise(p * 2.13 + 7.1) * 0.3 + Noise(p * 4.7 + 3.3) * 0.15; }

            // Passes world position, screen position and the 0 (centre) .. 1 (shore) value.
            Varyings vert(Attributes a)
            {
                Varyings o;
                VertexPositionInputs p = GetVertexPositionInputs(a.pos.xyz);
                o.pos = p.positionCS; o.wpos = p.positionWS;
                o.screen = ComputeScreenPos(p.positionCS);
                o.shore = a.uv2.x;
                o.fog = ComputeFogFactor(p.positionCS.z);
                return o;
            }

            // Murky water from scene depth, slow ripples, then floating moss and duckweed on top.
            half4 frag(Varyings i) : SV_Target
            {
                float2 suv = i.screen.xy / i.screen.w;
                float2 xz = i.wpos.xz;
                float t = fmod(_Time.y, 3600.0);

                // water: how much water lies between the surface and the bottom
                float sceneEye = LinearEyeDepth(SampleSceneDepth(suv), _ZBufferParams);
                float depth = max(0.0, sceneEye - i.screen.w);
                float murk = saturate(depth / max(_Murk, 0.01));
                half3 bottom = SampleSceneColor(suv) * half3(0.55, 0.6, 0.4);   // tinted, as if seen through peaty water
                half3 water = lerp(bottom, lerp(_ShallowColor.rgb, _DeepColor.rgb, murk), 0.35 + 0.65 * murk);

                // very slow ripples only bend the normal a little: ponds are nearly glass-still
                float2 rip = float2(Noise(xz * 0.8 + t * 0.15) - 0.5, Noise(xz * 0.8 + 11.0 - t * 0.12) - 0.5);
                float3 n = normalize(float3(rip.x * 0.12, 1.0, rip.y * 0.12));

                // moss: big patches, more of them near the shore, drifting together
                float2 drift = float2(t * _Drift, t * _Drift * 0.6);
                float m = Fbm((xz + drift) / max(_MossScale, 0.1));
                float cover = _MossCover * (0.35 + 0.65 * smoothstep(0.3, 1.0, i.shore));
                float moss = smoothstep(1.0 - cover - 0.06, 1.0 - cover + 0.06, m);
                // duckweed: tiny bright specks scattered around the moss edges and along the shore
                float speck = step(0.82 - 0.2 * i.shore, Hash(floor((xz + drift) * 9.0)));
                float duck = speck * smoothstep(0.2, 0.6, m + i.shore * 0.3) * (1.0 - moss);
                half3 mossCol = lerp(_MossColor.rgb, _DuckweedColor.rgb, Noise(xz * 1.7) * 0.6);

                Light l = GetMainLight();
                float3 view = normalize(GetWorldSpaceViewDir(i.wpos));

                // open water: dull sky reflection by fresnel + small sun glint
                float fres = pow(1.0 - saturate(dot(n, view)), 4.0);
                half3 sky = GlossyEnvironmentReflection(reflect(-view, n), 0.25, 1.0);
                half3 col = lerp(water, sky, fres * _Reflection);
                col += l.color * pow(saturate(dot(reflect(-l.direction, n), view)), 200.0) * _SunSpec;

                // floating plants: matte, lit like ground
                half3 plantLight = l.color * saturate(l.direction.y) * 0.8 + SampleSH(float3(0, 1, 0));
                col = lerp(col, mossCol * plantLight, moss);
                col = lerp(col, _DuckweedColor.rgb * plantLight, duck);

                // soft edge where the water meets the bank
                half alpha = saturate(depth / 0.15);
                alpha = max(alpha, max(moss, duck));                    // floating plants are fully solid

                col = MixFog(col, i.fog);
                return half4(col, alpha);
            }
            ENDHLSL
        }
    }
}
