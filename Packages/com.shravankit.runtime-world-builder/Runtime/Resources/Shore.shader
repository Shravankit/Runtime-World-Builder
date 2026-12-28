// Ground between the terrain edge and the sea (see SurroundingWater.cs). Uses the terrain's own textures:
// vertex colour rgb = the terrain's layer weights at the edge, a = how much they still count here.
// Further out: grass on gentle ground, rock on steep ground, sand along the water.
Shader "RuntimeWorldBuilder/Shore"
{
    Properties
    {
        _Layer0 ("Grass", 2D) = "gray" {}
        _Layer1 ("Soil", 2D) = "gray" {}
        _Layer2 ("Rock", 2D) = "gray" {}
        _Sand ("Sand tint", Color) = (0.62, 0.53, 0.38, 1)
        _SeaLevel ("Sea level (m)", Float) = 0
    }
    SubShader
    {
        Tags { "RenderType"="Opaque" "Queue"="Geometry" "RenderPipeline"="UniversalPipeline" }

        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

        CBUFFER_START(UnityPerMaterial)
            float4 _Layer0_ST, _Layer1_ST, _Layer2_ST;
            float4 _Sand;
            float _SeaLevel;
        CBUFFER_END

        struct Attributes { float4 positionOS : POSITION; float3 normalOS : NORMAL; float4 color : COLOR; };
        struct Varyings
        {
            float4 positionCS : SV_POSITION;
            float3 posWS : TEXCOORD0;
            float3 normalWS : TEXCOORD1;
            float4 color : TEXCOORD2;
            float fog : TEXCOORD3;
        };

        Varyings vert(Attributes i)
        {
            Varyings o;
            o.posWS = TransformObjectToWorld(i.positionOS.xyz);
            o.positionCS = TransformWorldToHClip(o.posWS);
            o.normalWS = TransformObjectToWorldNormal(i.normalOS);
            o.color = i.color;
            o.fog = ComputeFogFactor(o.positionCS.z);
            return o;
        }
        ENDHLSL

        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode"="UniversalForward" }
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.5
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma multi_compile_fragment _ _SHADOWS_SOFT
            #pragma multi_compile_fog

            TEXTURE2D(_Layer0); SAMPLER(sampler_Layer0);
            TEXTURE2D(_Layer1); SAMPLER(sampler_Layer1);
            TEXTURE2D(_Layer2); SAMPLER(sampler_Layer2);

            half4 frag(Varyings i) : SV_Target
            {
                float3 n = normalize(i.normalWS);
                float2 p = i.posWS.xz;
                float3 grass = SAMPLE_TEXTURE2D(_Layer0, sampler_Layer0, p * _Layer0_ST.xy).rgb;
                float3 soil  = SAMPLE_TEXTURE2D(_Layer1, sampler_Layer1, p * _Layer1_ST.xy).rgb;
                float3 rock  = SAMPLE_TEXTURE2D(_Layer2, sampler_Layer2, p * _Layer2_ST.xy).rgb;

                // steepness decides the ground; the rock's own brightness breaks up the border
                float steep = 1.0 - n.y + (dot(rock, 0.333) - 0.4) * 0.12;
                float3 w = float3(0, 0, smoothstep(0.14, 0.24, steep));
                w.y = smoothstep(0.08, 0.15, steep) * (1.0 - w.z) * 0.7;
                w.x = 1.0 - w.y - w.z;
                w = lerp(w, i.color.rgb / max(dot(i.color.rgb, 1.0), 1e-3), i.color.a);
                float3 albedo = grass * w.x + soil * w.y + rock * w.z;

                // beach: sand up to a few metres above the water, wet and darker right at it
                float above = i.posWS.y - _SeaLevel;
                float sand = (1.0 - smoothstep(1.5, 4.0, above + (dot(soil, 0.333) - 0.35) * 5.0)) * (1.0 - w.z * 0.7);
                albedo = lerp(albedo, _Sand.rgb * (0.75 + 0.6 * dot(soil, 0.333)), sand);
                albedo *= lerp(0.55, 1.0, smoothstep(0.1, 1.0, above));

                Light light = GetMainLight(TransformWorldToShadowCoord(i.posWS));
                float3 lit = light.color * saturate(dot(n, light.direction)) * light.shadowAttenuation + SampleSH(n);
                return half4(MixFog(albedo * lit, i.fog), 1);
            }
            ENDHLSL
        }

        // the water reads the depth of the ground below it
        Pass
        {
            Name "DepthOnly"
            Tags { "LightMode"="DepthOnly" }
            ColorMask R
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            half frag(Varyings i) : SV_Target { return i.positionCS.z; }
            ENDHLSL
        }
        Pass
        {
            Name "DepthNormals"
            Tags { "LightMode"="DepthNormals" }
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            half4 frag(Varyings i) : SV_Target { return half4(normalize(i.normalWS), 0); }
            ENDHLSL
        }
    }
    FallBack Off
}
