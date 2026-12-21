// Falling water sheet: white streaks stretched along the fall, scrolling down and speeding up with the drop,
// see-through blue-green between them, soft sides. Loaded from Resources so it is always in builds.
Shader "RuntimeWorldBuilder/Waterfall"
{
    Properties
    {
        _Color ("Water colour", Color) = (0.35, 0.52, 0.55, 0.6)
        _FoamColor ("Foam colour", Color) = (0.92, 0.95, 0.97, 0.9)
        _Speed ("Fall speed (m/s)", Float) = 5
        _StreakScale ("Streaks across", Float) = 12
        _Length ("Sheet length (m)", Float) = 10
    }
    SubShader
    {
        Tags { "RenderType" = "Transparent" "Queue" = "Transparent" "RenderPipeline" = "UniversalPipeline" }
        Blend SrcAlpha OneMinusSrcAlpha
        ZWrite Off
        Cull Off

        Pass
        {
            Tags { "LightMode" = "UniversalForward" }
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_fog
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

            CBUFFER_START(UnityPerMaterial)
                half4 _Color, _FoamColor;
                float _Speed, _StreakScale, _Length;
            CBUFFER_END

            struct Attributes { float4 pos : POSITION; float2 uv : TEXCOORD0; };
            struct Varyings { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; float fog : TEXCOORD1; };

            // sin-free hash: stays stable for large coordinates (sin-based ones band after a few minutes)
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
                return lerp(lerp(Hash(i), Hash(i + float2(1, 0)), f.x),
                            lerp(Hash(i + float2(0, 1)), Hash(i + 1), f.x), f.y);
            }

            // Passes the sheet's UV (x = across, y = metres down the fall) and fog factor to the fragment.
            Varyings vert(Attributes a)
            {
                Varyings o;
                o.pos = TransformObjectToHClip(a.pos.xyz);
                o.uv = a.uv;
                o.fog = ComputeFogFactor(o.pos.z);
                return o;
            }

            // Scrolling streaks + foam that thickens toward the bottom, lit by the main light.
            half4 frag(Varyings i) : SV_Target
            {
                float down = saturate(i.uv.y / max(_Length, 0.01));        // 0 at the lip, 1 at the pool
                // One scroll speed for the whole sheet. (Scrolling faster lower down squeezes the pattern more every
                // second and turns it into horizontal bands.) Wrapped so the noise input never grows huge.
                float scroll = fmod(_Time.y * _Speed, 4096.0);
                float y = i.uv.y - scroll;

                // long thin streaks: fine across the sheet, very stretched along the fall
                float streak = Noise(float2(i.uv.x * _StreakScale, y * 0.12)) * 0.55
                             + Noise(float2(i.uv.x * _StreakScale * 2.7 + 3.1, y * 0.25)) * 0.3
                             + Noise(float2(i.uv.x * _StreakScale * 6.0 + 9.7, y * 0.6)) * 0.15;

                // glassy, mostly clear water over the lip that breaks up into white water as it falls
                float breakUp = smoothstep(0.0, 0.45, down);
                float foam = smoothstep(lerp(0.75, 0.3, breakUp), lerp(0.95, 0.75, breakUp), streak);
                half4 c = lerp(_Color, _FoamColor, foam);
                c.a = lerp(_Color.a * lerp(0.7, 0.35, breakUp), _FoamColor.a, foam);   // gaps between streaks get thinner

                // ragged sides that pull in as the water spreads into strands
                float side = min(i.uv.x, 1 - i.uv.x);
                float ragged = Noise(float2(i.uv.x * 4.0 + (i.uv.x > 0.5 ? 50 : 0), y * 0.3)) * 0.18 * (0.3 + down);
                c.a *= smoothstep(0.0, 0.08, side - ragged);
                c.a *= smoothstep(0.0, 0.04, down);                        // no hard line at the lip

                Light l = GetMainLight();
                c.rgb *= l.color * 0.65 + 0.45;                            // simple lighting: follows the sun colour
                c.rgb = MixFog(c.rgb, i.fog);
                return c;
            }
            ENDHLSL
        }
    }
}
