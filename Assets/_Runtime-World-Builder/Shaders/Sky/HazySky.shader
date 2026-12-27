// HDRI skybox that fades into haze at and below the horizon. An HDRI has nothing useful below the horizon, so from
// a high camera the area around the terrain showed as a smeared dark blue.
// The haze is the scene's fog colour (Lighting > Environment > Fog), so distant terrain and sky always match.
Shader "RuntimeWorldBuilder/Hazy Sky"
{
    Properties
    {
        [NoScaleOffset] _Tex ("HDRI cubemap", Cube) = "grey" {}
        [Gamma] _Exposure ("Exposure", Range(0, 8)) = 1
        _Rotation ("Rotation", Range(0, 360)) = 0
        _HazeHeight ("Haze height above horizon (0 none .. 1 straight up)", Range(0.001, 1)) = 0.15
    }
    SubShader
    {
        Tags { "Queue" = "Background" "RenderType" = "Background" "PreviewType" = "Skybox" }
        Cull Off
        ZWrite Off

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            samplerCUBE _Tex;
            half4 _Tex_HDR;
            half _Exposure;
            float _Rotation, _HazeHeight;

            struct v2f
            {
                float4 pos : SV_POSITION;
                float3 dir : TEXCOORD0;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            // Turns the sky dome by _Rotation (same direction as Unity's Skybox/Cubemap); dir stays unrotated.
            v2f vert(appdata_base v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                float s, c;
                sincos(radians(_Rotation), s, c);
                float3 p = v.vertex.xyz;
                o.pos = UnityObjectToClipPos(float3(c * p.x - s * p.z, p.y, s * p.x + c * p.z));
                o.dir = p;
                return o;
            }

            // HDRI above the horizon, fog colour below it, smooth in between.
            half4 frag(v2f i) : SV_Target
            {
                half3 sky = DecodeHDR(texCUBE(_Tex, i.dir), _Tex_HDR) * _Exposure;
                float clear = smoothstep(0, _HazeHeight, normalize(i.dir).y);
                return half4(lerp(unity_FogColor.rgb, sky, clear), 1);
            }
            ENDCG
        }
    }
}
