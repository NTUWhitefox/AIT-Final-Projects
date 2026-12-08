Shader "AIT/District Facade Paint"
{
    Properties
    {
        [MainTexture] _BaseMap("Palette", 2D) = "white" {}
        [MainColor] _BaseColor("Facade Tint", Color) = (1,1,1,1)
        _ShopTrim("Shop Trim", Color) = (0,0,0,0)
        [HideInInspector] _FrontPlane("Front Projection", Vector) = (0,0,0,0)
        _FinishMap("Wall Surface", 2D) = "white" {}
        _FinishScale("Wall Surface Scale", Float) = 1
        _Repaint("Wall Repaint", Float) = 0
        _Smoothness("Smoothness", Range(0, 1)) = .22
        [HideInInspector] _Cull("Cull", Float) = 2
    }
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "RenderType"="Opaque" "Queue"="Geometry" }
        Pass
        {
            Name "FacadePaint"
            Tags { "LightMode"="UniversalForwardOnly" }
            HLSLPROGRAM
            #pragma vertex Vertex
            #pragma fragment Fragment
            #pragma multi_compile_instancing
            #pragma multi_compile_fog
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma multi_compile_fragment _ _SHADOWS_SOFT
            #pragma shader_feature_local_fragment _FACADE_FINISH
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

            TEXTURE2D(_BaseMap);
            SAMPLER(sampler_BaseMap);
            TEXTURE2D(_FinishMap);
            SAMPLER(sampler_FinishMap);
            CBUFFER_START(UnityPerMaterial)
                float4 _BaseMap_ST;
                half4 _BaseColor;
                half4 _ShopTrim;
                float4 _FrontPlane;
                float _FinishScale;
                half _Repaint;
                half _Smoothness;
            CBUFFER_END

            struct Attributes
            {
                float3 positionOS : POSITION;
                half3 normalOS : NORMAL;
                float2 uv : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                half3 normalWS : TEXCOORD1;
                float2 uv : TEXCOORD2;
                half fog : TEXCOORD3;
                half front : TEXCOORD4;
                UNITY_VERTEX_OUTPUT_STEREO
            };
            Varyings Vertex(Attributes input)
            {
                Varyings output;
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);
                VertexPositionInputs position = GetVertexPositionInputs(input.positionOS);
                output.positionCS = position.positionCS;
                output.positionWS = position.positionWS;
                output.normalWS = TransformObjectToWorldNormal(input.normalOS);
                output.uv = TRANSFORM_TEX(input.uv, _BaseMap);
                output.fog = ComputeFogFactor(position.positionCS.z);
                output.front = dot(float4(input.positionOS, 1), _FrontPlane);
                return output;
            }
            half4 Fragment(Varyings input) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
                half3 baseColour = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uv).rgb;
                half hi = max(baseColour.r, max(baseColour.g, baseColour.b));
                half lo = min(baseColour.r, min(baseColour.g, baseColour.b));
                half3 normal = NormalizeNormalPerPixel(input.normalWS);
                half upright = 1 - smoothstep(.22h, .52h, abs(normal.y));
                half neutral = dot(baseColour, half3(.30h, .58h, .12h));
                half legacyMask = smoothstep(.20h, .50h, lo) * (1 - smoothstep(.19h, .43h, hi - lo));
                half repaintMask = smoothstep(.15h, .36h, neutral) * (1 - smoothstep(.28h, .52h, hi - lo));
                half wall = upright * lerp(legacyMask, repaintMask, _Repaint);
                half3 paint = _BaseColor.rgb * lerp(baseColour, lerp(.83h, 1.08h, neutral), _Repaint);
                #if defined(_FACADE_FINISH)
                    float2 horizontal = normalize(float2(normal.z, -normal.x) + float2(.0001, 0));
                    float2 surfaceUV = float2(dot(input.positionWS.xz, horizontal), input.positionWS.y) * _FinishScale;
                    half3 finish = SAMPLE_TEXTURE2D(_FinishMap, sampler_FinishMap, surfaceUV).rgb;
                    paint *= lerp(.82h, 1.13h, dot(finish, half3(.30h, .58h, .12h)));
                #endif
                half3 albedo = lerp(baseColour, paint, wall);
                half storefront = smoothstep(2.25, 2.75, input.positionWS.y) * (1 - smoothstep(3.70, 4.20, input.positionWS.y));
                half accented = storefront * smoothstep(-.87h, -.40h, input.front)
                    * smoothstep(.06h, .15h, hi - lo) * smoothstep(.065h, .16h, hi);
                albedo = lerp(albedo, _ShopTrim.rgb * lerp(.72h, 1.31h, hi), accented * _ShopTrim.a * .92h);

                InputData lighting = (InputData)0;
                lighting.positionWS = input.positionWS;
                lighting.normalWS = normal;
                lighting.viewDirectionWS = GetWorldSpaceNormalizeViewDir(input.positionWS);
                lighting.shadowCoord = TransformWorldToShadowCoord(input.positionWS);
                lighting.bakedGI = SampleSH(lighting.normalWS);
                lighting.normalizedScreenSpaceUV = GetNormalizedScreenSpaceUV(input.positionCS);
                SurfaceData surface = (SurfaceData)0;
                surface.albedo = albedo;
                surface.smoothness = _Smoothness;
                surface.metallic = 0;
                surface.occlusion = 1;
                surface.alpha = 1;
                half4 colour = UniversalFragmentPBR(lighting, surface);
                return half4(MixFog(colour.rgb, input.fog), 1);
            }
            ENDHLSL
        }
        UsePass "Universal Render Pipeline/Lit/ShadowCaster"
        UsePass "Universal Render Pipeline/Lit/DepthOnly"
    }
}
