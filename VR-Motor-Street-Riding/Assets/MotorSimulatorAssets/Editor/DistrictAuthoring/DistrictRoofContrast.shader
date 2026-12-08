Shader "Hidden/AIT/District Roof Contrast"
{
    Properties
    {
        _RoofCutoff ("Roof height cutoff", Float) = 0
    }
    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" "Queue" = "Transparent" "RenderType" = "Transparent" }
        Pass
        {
            Blend SrcAlpha OneMinusSrcAlpha
            ZWrite Off
            Offset -1, -1

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            CBUFFER_START(UnityPerMaterial)
                float _RoofCutoff;
            CBUFFER_END

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS : NORMAL;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float height : TEXCOORD0;
                half up : TEXCOORD1;
            };

            Varyings Vert(Attributes input)
            {
                Varyings output;
                float3 world = TransformObjectToWorld(input.positionOS.xyz);
                // At street level vertex work ends here without tinting the model.
                bool viewFromAbove = unity_OrthoParams.w > .5 && UNITY_MATRIX_V[2].y > .98;
                output.positionCS = viewFromAbove ? TransformWorldToHClip(world) : float4(2, 2, 2, 1);
                output.height = world.y;
                output.up = TransformObjectToWorldNormal(input.normalOS).y;
                return output;
            }

            half4 Frag(Varyings input) : SV_Target
            {
                clip(input.height - _RoofCutoff);
                clip(input.up - .48h);
                return half4(.72h, .48h, .24h, .76h);
            }
            ENDHLSL
        }
    }
}
