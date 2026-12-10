// Procedural grass for URP, drawn with Graphics.DrawMeshInstancedIndirect by ProceduralGrass.cs.
// Each instance is a small cluster of blades; per-instance data comes from _Instances (SV_InstanceID).
Shader "RuntimeWorldBuilder/ProceduralGrass"
{
    Properties
    {
        [Header(Colour)]
        _BaseColor ("Root Colour", Color) = (0.07, 0.17, 0.04, 1)
        _TipColor ("Tip Colour", Color) = (0.42, 0.62, 0.18, 1)
        _DryColor ("Dry Colour", Color) = (0.72, 0.64, 0.32, 1)
        _DryAmount ("Dry Amount", Range(0, 1)) = 0.55
        _ColorVariation ("Per-blade Variation", Range(0, 0.5)) = 0.18
        _AOStrength ("Root Occlusion", Range(0, 1)) = 0.65

        [Header(Lighting)]
        _NormalBlend ("Terrain Normal Blend", Range(0, 1)) = 0.65
        _Translucency ("Translucency", Range(0, 3)) = 1.0
        _Specular ("Specular", Range(0, 1)) = 0.12
        _Smoothness ("Specular Tightness", Range(4, 128)) = 32

        [Header(Wind)]
        _WindDirection ("Wind Direction (XZ)", Vector) = (1, 0, 0.35, 0)
        _WindStrength ("Wind Strength", Range(0, 2)) = 0.4
        _WindSpeed ("Wind Speed", Range(0, 5)) = 1.3
        _WindScale ("Gust Size (1/m)", Range(0.005, 0.5)) = 0.05
        _Flutter ("Flutter", Range(0, 1)) = 0.25
    }

    SubShader
    {
        Tags { "RenderType" = "Opaque" "RenderPipeline" = "UniversalPipeline" "Queue" = "Geometry" }
        Cull Off

        HLSLINCLUDE
        #pragma target 4.5
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

        struct GrassInstance
        {
            float4 posYaw;        // xyz root position (world), w yaw (radians)
            float4 normalHeight;  // xyz terrain normal, w height scale (metres)
            float4 extra;         // x width scale, y dryness 0..1, z random 0..1, w unused
        };
        StructuredBuffer<GrassInstance> _Instances;

        // set by ProceduralGrass.cs (global so every pass sees it)
        float4 _GrassFade;        // x fade-out start, y fade-out end (layer range), z width boost at far distance
        float4 _GrassFadeIn;      // x fade-in start, y fade-in end (0,0 = no fade-in; used by the far LOD layer)

        // interaction (player / GrassInteractor + trampled trail), set by ProceduralGrass.cs
        #define MAX_PUSH 16
        float4 _GrassPushPos[MAX_PUSH];     // xyz position, w radius
        float4 _GrassPushWeight[MAX_PUSH];  // x weight 0..1
        float _GrassPushCount;
        float _GrassPushStrength;

        CBUFFER_START(UnityPerMaterial)
            half4 _BaseColor, _TipColor, _DryColor;
            half _DryAmount, _ColorVariation, _AOStrength;
            half _NormalBlend, _Translucency, _Specular, _Smoothness;
            float4 _WindDirection;
            float _WindStrength, _WindSpeed, _WindScale, _Flutter;
        CBUFFER_END

        float Hash21(float2 p)
        {
            p = frac(p * float2(123.34, 456.21));
            p += dot(p, p + 45.32);
            return frac(p.x * p.y);
        }

        float ValueNoise(float2 p)
        {
            float2 i = floor(p), f = frac(p);
            f = f * f * (3.0 - 2.0 * f);
            float a = Hash21(i), b = Hash21(i + float2(1, 0));
            float c = Hash21(i + float2(0, 1)), d = Hash21(i + float2(1, 1));
            return lerp(lerp(a, b, f.x), lerp(c, d, f.x), f.y);
        }

        struct Attributes
        {
            float3 positionOS : POSITION;
            float3 normalOS   : NORMAL;
            float4 color      : COLOR;      // r = per-blade random
            float2 uv         : TEXCOORD0;  // x = side, y = height along blade 0..1
            uint instanceID   : SV_InstanceID;
        };

        struct GrassVertex
        {
            float3 positionWS;
            float3 bladeNormalWS;
            float3 terrainNormalWS;
            float height01;
            float shade;
            float dry;
        };

        GrassVertex BuildGrassVertex(Attributes v)
        {
            GrassInstance g = _Instances[v.instanceID];
            float3 root = g.posYaw.xyz;
            float s, c;
            sincos(g.posYaw.w, s, c);

            // distance fade: blades sink into the ground and get wider (so fewer far blades still cover)
            float dist = distance(root.xz, _WorldSpaceCameraPos.xz);
            float fade = 1.0 - smoothstep(_GrassFade.x, _GrassFade.y, dist);
            if (_GrassFadeIn.y > 0.0) fade *= smoothstep(_GrassFadeIn.x, _GrassFadeIn.y, dist);
            float widen = lerp(1.0, _GrassFade.z, saturate(dist / max(_GrassFade.y, 1e-3)));

            float3 p = v.positionOS;
            p.xz *= g.extra.x * widen;
            p.y  *= g.normalHeight.w * fade;

            // yaw
            p = float3(p.x * c - p.z * s, p.y, p.x * s + p.z * c);
            float3 n = float3(v.normalOS.x * c - v.normalOS.z * s, v.normalOS.y, v.normalOS.x * s + v.normalOS.z * c);

            // wind: travelling gusts + per-blade flutter, weighted by height^2 so roots stay planted
            float h = v.uv.y;
            float2 wdir = normalize(_WindDirection.xz + float2(1e-5, 0));
            float t = _Time.y * _WindSpeed;
            float gust = ValueNoise(root.xz * _WindScale - wdir * t * 0.8);
            float flutter = sin(t * 4.0 + g.extra.z * 6.2832 + v.color.r * 3.0) * _Flutter * 0.35;
            float bend = (0.15 + gust * gust * 1.6 + flutter) * _WindStrength;
            float bendH = bend * h * h;
            p.xz += wdir * bendH * g.normalHeight.w * fade;
            p.y  *= 1.0 - saturate(bendH * bendH * 0.35);   // keep blade length roughly constant

            // interaction: bend away from the player / interactors and flatten under them
            float2 push = 0;
            float flat = 0;
            int cnt = (int)_GrassPushCount;
            for (int k = 0; k < cnt; k++)
            {
                float4 ip = _GrassPushPos[k];
                float2 d = root.xz - ip.xz;
                float len = length(d);
                float f = saturate(1.0 - len / max(ip.w, 1e-3)) * step(abs(root.y - ip.y), 2.5) * _GrassPushWeight[k].x;
                f = f * f * (3.0 - 2.0 * f);
                push += (d / max(len, 1e-3)) * f;
                flat = max(flat, f);
            }
            push *= _GrassPushStrength;
            flat = saturate(flat * _GrassPushStrength);
            p.xz += push * g.normalHeight.w * fade * h * 1.2;
            p.y  *= 1.0 - flat * 0.75;

            GrassVertex o;
            o.positionWS = root + p;
            o.bladeNormalWS = normalize(n + float3(wdir.x, 0, wdir.y) * bendH * 0.5 + float3(push.x, 0, push.y) * 0.6);
            o.terrainNormalWS = normalize(g.normalHeight.xyz);
            o.height01 = h;
            o.shade = v.color.r * 0.6 + g.extra.z * 0.4;
            o.dry = g.extra.y;
            return o;
        }
        ENDHLSL

        // ------------------------------------------------------------------ forward
        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode" = "UniversalForward" }

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE
            #pragma multi_compile_fragment _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH
            #pragma multi_compile_fog
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                float3 bladeN     : TEXCOORD1;
                float3 terrainN   : TEXCOORD2;
                float4 data       : TEXCOORD3;   // x height01, y shade, z dry, w fog
            };

            Varyings Vert(Attributes v)
            {
                GrassVertex g = BuildGrassVertex(v);
                Varyings o;
                o.positionWS = g.positionWS;
                o.positionCS = TransformWorldToHClip(g.positionWS);
                o.bladeN = g.bladeNormalWS;
                o.terrainN = g.terrainNormalWS;
                o.data = float4(g.height01, g.shade, g.dry, ComputeFogFactor(o.positionCS.z));
                return o;
            }

            half4 Frag(Varyings i, bool front : SV_IsFrontFace) : SV_Target
            {
                float h = i.data.x;
                float3 bladeN = normalize(i.bladeN) * (front ? 1.0 : -1.0);
                float3 N = normalize(lerp(bladeN, normalize(i.terrainN), _NormalBlend));
                float3 V = normalize(GetWorldSpaceViewDir(i.positionWS));

                // albedo: root -> tip gradient, patchy dry tint, per-blade brightness jitter
                half3 albedo = lerp(_BaseColor.rgb, _TipColor.rgb, smoothstep(0.0, 1.0, h));
                half3 dry = _DryColor.rgb * lerp(0.55, 1.0, h);
                albedo = lerp(albedo, dry, saturate(i.data.z * _DryAmount));
                albedo *= 1.0 + (i.data.y - 0.5) * 2.0 * _ColorVariation;
                half ao = lerp(1.0 - _AOStrength, 1.0, h);

                Light light = GetMainLight(TransformWorldToShadowCoord(i.positionWS));
                half atten = light.distanceAttenuation * light.shadowAttenuation;
                float3 L = light.direction;

                half wrap = saturate(dot(N, L) * 0.6 + 0.4);
                half trans = pow(saturate(dot(V, -L)), 4.0) * _Translucency * h;
                float3 H = normalize(L + V);
                half spec = pow(saturate(dot(N, H)), _Smoothness) * _Specular * h;

                half3 color = SampleSH(N) * albedo * ao;
                color += light.color * atten * (albedo * (wrap * ao + trans) + spec);

                color = MixFog(color, i.data.w);
                return half4(color, 1);
            }
            ENDHLSL
        }

        // ------------------------------------------------------------------ shadows (only used when castShadows is on)
        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode" = "ShadowCaster" }
            ZWrite On ZTest LEqual ColorMask 0

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Shadows.hlsl"
            float3 _LightDirection;

            float4 Vert(Attributes v) : SV_POSITION
            {
                GrassVertex g = BuildGrassVertex(v);
                float4 cs = TransformWorldToHClip(ApplyShadowBias(g.positionWS, g.terrainNormalWS, _LightDirection));
                #if UNITY_REVERSED_Z
                    cs.z = min(cs.z, UNITY_NEAR_CLIP_VALUE);
                #else
                    cs.z = max(cs.z, UNITY_NEAR_CLIP_VALUE);
                #endif
                return cs;
            }
            half4 Frag() : SV_Target { return 0; }
            ENDHLSL
        }

        // ------------------------------------------------------------------ depth (depth priming / depth texture)
        Pass
        {
            Name "DepthOnly"
            Tags { "LightMode" = "DepthOnly" }
            ZWrite On ColorMask R

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            float4 Vert(Attributes v) : SV_POSITION { return TransformWorldToHClip(BuildGrassVertex(v).positionWS); }
            half Frag() : SV_Target { return 0; }
            ENDHLSL
        }

        // ------------------------------------------------------------------ depth + normals (SSAO etc.)
        Pass
        {
            Name "DepthNormals"
            Tags { "LightMode" = "DepthNormals" }
            ZWrite On

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            struct V2F { float4 positionCS : SV_POSITION; float3 normalWS : TEXCOORD0; };
            V2F Vert(Attributes v)
            {
                GrassVertex g = BuildGrassVertex(v);
                V2F o;
                o.positionCS = TransformWorldToHClip(g.positionWS);
                o.normalWS = normalize(lerp(g.bladeNormalWS, g.terrainNormalWS, _NormalBlend));
                return o;
            }
            half4 Frag(V2F i) : SV_Target { return half4(NormalizeNormalPerPixel(i.normalWS), 0); }
            ENDHLSL
        }
    }
    FallBack Off
}
