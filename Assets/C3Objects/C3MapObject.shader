// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

Shader "C3/Map Object"
{
    Properties
    {
        [HideInInspector] _C3MarkerFloor("Marker base height", Float) = 0
        [HideInInspector] _C3MarkerRow0("Marker transform row 0", Vector) = (1,0,0,0)
        [HideInInspector] _C3MarkerRow1("Marker transform row 1", Vector) = (0,1,0,0)
        [HideInInspector] _C3MarkerRow2("Marker transform row 2", Vector) = (0,0,1,0)
        [HideInInspector] _C3MarkerRow3("Marker transform row 3", Vector) = (0,0,0,1)
        [HideInInspector] _C3MarkerSource("Marker source", Float) = 0
        [HideInInspector] _C3MarkerVertices("Marker vertices", 2D) = "black" {}
        [HideInInspector] _C3MarkerState("Marker animation", Vector) = (0, 0, 1, 0)
        [HideInInspector] _C3Drape("Terrain drape", Float) = 0
        [HideInInspector] _C3DrapeLift("Terrain lift", Float) = 0.02
        _BaseMap("Texture", 2D) = "white" {}
        _TeamColor("Team color", Vector) = (1, 0, 0, 1)
        _UseTeamColor("Use team color", Float) = 0
        _UseVertexColor("Use vertex color", Float) = 0
        _UseTextureAlpha("Use texture alpha", Float) = 0
        _UvTransform("UV scale and offset", Vector) = (1, 1, 0, 0)
        _AmbientColor("Material ambient", Vector) = (0.25, 0.25, 0.25, 1)
        _DiffuseColor("Material diffuse", Vector) = (0.78, 0.78, 0.78, 1)
        _EmissionColor("Material emission", Vector) = (0, 0, 0, 1)
        _SpecularColor("Material specular", Vector) = (0, 0, 0, 1)
        _Shininess("Material shininess", Float) = 16
        _NoLighting("No lighting", Float) = 0
        _ShaderProfile("Cossacks shader profile", Float) = 0
        _C3TreeSwayMode("Tree sway mode", Float) = 0
        _ReceiveShadows("Receive shadows", Float) = 1
        _AlphaClip("Alpha clip", Float) = 0
        _AlphaCutoff("Alpha cutoff", Float) = 0.5
        _ObjectOpacity("Object opacity", Float) = 1
        _CastShadows("Cast shadows", Float) = 1
        [HideInInspector] _C3BonePoses("Bone poses", 2D) = "black" {}
        [HideInInspector] _C3SkinEnabled("Skin enabled", Float) = 0
        [HideInInspector] _C3AnimationPhase("Random loop phase", Float) = 0
        [HideInInspector] _C3Flight("Flight loop", Vector) = (0, 0, 0, 0)
        [HideInInspector] _C3FlightTrack("Flight track", Vector) = (0, 0, 0, 0)
        [HideInInspector] _C3FlightForward("Flight forward", Vector) = (0, 0, 0, 0)
        [HideInInspector] _C3AnimationSequence("Idle sequence", Vector) = (0, 0, 0, 0)
        [HideInInspector] _C3AnimationInfo("Animation info", Vector) = (1, 33, 1, 0)
        [HideInInspector] _C3AnimationState("Animation state", Vector) = (0, 0, 1, 0)
        [HideInInspector] _C3AnimationBlendSource("Animation blend source", Vector) = (0, 0, 1, 0)
        [HideInInspector] _C3AnimationTransition("Animation transition", Vector) = (0, 0, 0, 0)
        [HideInInspector] _C3CorpseFade("Corpse fade", Vector) = (0, 0, 0, 0)
        [HideInInspector] _C3CorpseSink("Corpse sink", Vector) = (0, 0, 0, 0)
        [Enum(UnityEngine.Rendering.CullMode)] _Cull("Cull", Float) = 2
        [Enum(UnityEngine.Rendering.BlendMode)] _SrcBlend("Source blend", Float) = 1
        [Enum(UnityEngine.Rendering.BlendMode)] _DstBlend("Destination blend", Float) = 0
        [Toggle] _ZWrite("Z write", Float) = 1
        [Enum(UnityEngine.Rendering.CompareFunction)] _ZTest("Z test", Float) = 4
    }

    SubShader
    {
        Tags
        {
            "RenderPipeline" = "UniversalPipeline"
            "RenderType" = "Opaque"
            "Queue" = "Geometry"
        }

        Pass
        {
            Name "DepthNormals"
            Tags { "LightMode" = "DepthNormals" }

            ZWrite On
            Cull [_Cull]

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex DepthNormalsVertex
            #pragma fragment DepthNormalsFragment
            #pragma multi_compile_instancing
            #pragma multi_compile _ DOTS_INSTANCING_ON
            #pragma multi_compile_fragment _ _GBUFFER_NORMALS_OCT

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            TEXTURE2D(_BaseMap);
            SAMPLER(sampler_BaseMap);
            TEXTURE2D(_C3BonePoses);

            CBUFFER_START(UnityPerMaterial)
                float _C3Drape;
                float _C3DrapeLift;
                float _C3MarkerSource;
                float _C3MarkerFloor;
                float4 _C3MarkerRow0;
                float4 _C3MarkerRow1;
                float4 _C3MarkerRow2;
                float4 _C3MarkerRow3;
                float4 _C3MarkerState;
                float4 _TeamColor;
                float4 _UvTransform;
                float4 _AmbientColor;
                float4 _DiffuseColor;
                float4 _EmissionColor;
                float4 _SpecularColor;
                float _Shininess;
                float _UseTeamColor;
                float _UseVertexColor;
                float _UseTextureAlpha;
                float _NoLighting;
                float _ShaderProfile;
                float _C3TreeSwayMode;
                float _ReceiveShadows;
                float _AlphaClip;
                float _AlphaCutoff;
                float _ObjectOpacity;
                float _CastShadows;
                float _C3SkinEnabled;
                float _C3AnimationPhase;
                float4 _C3Flight;
                float4 _C3FlightTrack;
                float4 _C3FlightForward;
                float4 _C3AnimationSequence;
                float4 _C3AnimationInfo;
                float4 _C3AnimationState;
                float4 _C3AnimationBlendSource;
                float4 _C3AnimationTransition;
                float4 _C3CorpseFade;
                float4 _C3CorpseSink;
            CBUFFER_END
            #define C3_DRAPE_MATERIAL_BUFFER
            #include "Assets/C3Presentation/C3TerrainSurface.hlsl"

            #include "Assets/C3Objects/C3ObjectSkinning.hlsl"
            #include "Assets/C3Objects/C3TreeSway.hlsl"

            #ifdef UNITY_DOTS_INSTANCING_ENABLED
                UNITY_DOTS_INSTANCING_START(MaterialPropertyMetadata)
                    UNITY_DOTS_INSTANCED_PROP(float4, _C3AnimationState)
                    UNITY_DOTS_INSTANCED_PROP(float4, _C3AnimationBlendSource)
                    UNITY_DOTS_INSTANCED_PROP(float4, _C3AnimationTransition)
                    UNITY_DOTS_INSTANCED_PROP(float4, _C3CorpseFade)
                    UNITY_DOTS_INSTANCED_PROP(float4, _C3CorpseSink)
                UNITY_DOTS_INSTANCING_END(MaterialPropertyMetadata)

                static float4 unity_DOTS_Sampled_C3AnimationState;
                static float4 unity_DOTS_Sampled_C3AnimationBlendSource;
                static float4 unity_DOTS_Sampled_C3AnimationTransition;
                static float4 unity_DOTS_Sampled_C3CorpseFade;
                static float4 unity_DOTS_Sampled_C3CorpseSink;

                void SetupDOTSC3MaterialPropertyCaches()
                {
                    unity_DOTS_Sampled_C3AnimationState =
                        UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(
                            float4,
                            _C3AnimationState);
                    unity_DOTS_Sampled_C3AnimationBlendSource =
                        UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(
                            float4,
                            _C3AnimationBlendSource);
                    unity_DOTS_Sampled_C3AnimationTransition =
                        UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(
                            float4,
                            _C3AnimationTransition);
                    unity_DOTS_Sampled_C3CorpseFade =
                        UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(
                            float4,
                            _C3CorpseFade);
                    unity_DOTS_Sampled_C3CorpseSink =
                        UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(
                            float4,
                            _C3CorpseSink);
                }

                #undef UNITY_SETUP_DOTS_MATERIAL_PROPERTY_CACHES
                #define UNITY_SETUP_DOTS_MATERIAL_PROPERTY_CACHES() \
                    SetupDOTSC3MaterialPropertyCaches()
                #define _C3AnimationState unity_DOTS_Sampled_C3AnimationState
                #define _C3AnimationBlendSource unity_DOTS_Sampled_C3AnimationBlendSource
                #define _C3AnimationTransition unity_DOTS_Sampled_C3AnimationTransition
                #define _C3CorpseFade unity_DOTS_Sampled_C3CorpseFade
                #define _C3CorpseSink unity_DOTS_Sampled_C3CorpseSink
            #endif

            struct DepthNormalsAttributes
            {
                float4 positionOS : POSITION;
                float3 normalOS : NORMAL;
                float2 uv : TEXCOORD0;
                float4 boneIndices : TEXCOORD1;
                float4 boneWeights : TEXCOORD2;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct DepthNormalsVaryings
            {
                float4 positionCS : SV_POSITION;
                half3 normalWS : TEXCOORD0;
                float2 uv : TEXCOORD1;
                UNITY_VERTEX_INPUT_INSTANCE_ID
                UNITY_VERTEX_OUTPUT_STEREO
            };

            DepthNormalsVaryings DepthNormalsVertex(DepthNormalsAttributes input)
            {
                UNITY_SETUP_INSTANCE_ID(input);
                DepthNormalsVaryings output;
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);
                UNITY_TRANSFER_INSTANCE_ID(input, output);
                float3 positionOS;
                float3 normalOS;
                C3ApplyObjectSkinning(
                    input.positionOS.xyz,
                    input.normalOS,
                    input.boneIndices,
                    input.boneWeights,
                    _C3AnimationState,
                    _C3AnimationBlendSource,
                    _C3AnimationTransition,
                    positionOS,
                    normalOS);
                float3 positionWS = C3DrapePosition(TransformObjectToWorld(positionOS), positionOS.y);
                float3 normalWS = TransformObjectToWorldNormal(normalOS);
                C3SwayTree(positionOS, positionWS, normalWS);
                positionWS.y -= C3CorpseSinkDepth(_C3CorpseSink);
                C3Fly(positionWS, normalWS);
                output.positionCS = TransformWorldToHClip(positionWS);
                output.normalWS = normalWS;
                output.uv = input.uv * _UvTransform.xy + _UvTransform.zw;
                return output;
            }

            half4 DepthNormalsFragment(DepthNormalsVaryings input) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
                if (_AlphaClip > 0.5)
                {
                    half texelAlpha = SAMPLE_TEXTURE2D(
                        _BaseMap,
                        sampler_BaseMap,
                        input.uv).a;
                    half surfaceAlpha = lerp(
                        _DiffuseColor.a,
                        texelAlpha * _DiffuseColor.a,
                        saturate(_UseTextureAlpha));
                    clip(surfaceAlpha - _AlphaCutoff);
                }

                half3 normalWS = normalize(input.normalWS);

                #if defined(_GBUFFER_NORMALS_OCT)
                    float2 octNormalWS = PackNormalOctQuadEncode(normalWS);
                    float2 remappedOctNormalWS = saturate(octNormalWS * 0.5 + 0.5);
                    half3 packedNormalWS = PackFloat2To888(remappedOctNormalWS);
                    return half4(packedNormalWS, 0.0h);
                #else
                    return half4(normalWS, 0.0h);
                #endif
            }
            ENDHLSL
        }

        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode" = "UniversalForward" }

            Blend [_SrcBlend] [_DstBlend]
            ZWrite [_ZWrite]
            ZTest [_ZTest]
            Cull [_Cull]

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vertex
            #pragma fragment Fragment
            #pragma multi_compile_local_fragment _ C3_MARKER_OVERLAY
            #pragma multi_compile_instancing
            #pragma multi_compile _ DOTS_INSTANCING_ON
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma multi_compile_fragment _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
            #include "Assets/C3Rendering/C3Lighting.hlsl"
            #include "Assets/C3Rendering/C3ShotLight.hlsl"
            #include "Assets/C3EdgeWorld/C3EdgeMist.hlsl"

            TEXTURE2D(_BaseMap);
            SAMPLER(sampler_BaseMap);
            TEXTURE2D(_C3BonePoses);

            CBUFFER_START(UnityPerMaterial)
                float _C3Drape;
                float _C3DrapeLift;
                float _C3MarkerSource;
                float _C3MarkerFloor;
                float4 _C3MarkerRow0;
                float4 _C3MarkerRow1;
                float4 _C3MarkerRow2;
                float4 _C3MarkerRow3;
                float4 _C3MarkerState;
                float4 _TeamColor;
                float4 _UvTransform;
                float4 _AmbientColor;
                float4 _DiffuseColor;
                float4 _EmissionColor;
                float4 _SpecularColor;
                float _Shininess;
                float _UseTeamColor;
                float _UseVertexColor;
                float _UseTextureAlpha;
                float _NoLighting;
                float _ShaderProfile;
                float _C3TreeSwayMode;
                float _ReceiveShadows;
                float _AlphaClip;
                float _AlphaCutoff;
                float _ObjectOpacity;
                float _CastShadows;
                float _C3SkinEnabled;
                float _C3AnimationPhase;
                float4 _C3Flight;
                float4 _C3FlightTrack;
                float4 _C3FlightForward;
                float4 _C3AnimationSequence;
                float4 _C3AnimationInfo;
                float4 _C3AnimationState;
                float4 _C3AnimationBlendSource;
                float4 _C3AnimationTransition;
                float4 _C3CorpseFade;
                float4 _C3CorpseSink;
            CBUFFER_END
            #define C3_DRAPE_MATERIAL_BUFFER
            #include "Assets/C3Presentation/C3TerrainSurface.hlsl"

            #include "Assets/C3Objects/C3ObjectSkinning.hlsl"
            #include "Assets/C3Objects/C3TreeSway.hlsl"

            #ifdef UNITY_DOTS_INSTANCING_ENABLED
                UNITY_DOTS_INSTANCING_START(MaterialPropertyMetadata)
                    UNITY_DOTS_INSTANCED_PROP(float4, _C3AnimationState)
                    UNITY_DOTS_INSTANCED_PROP(float4, _C3AnimationBlendSource)
                    UNITY_DOTS_INSTANCED_PROP(float4, _C3AnimationTransition)
                    UNITY_DOTS_INSTANCED_PROP(float4, _C3CorpseFade)
                    UNITY_DOTS_INSTANCED_PROP(float4, _C3CorpseSink)
                UNITY_DOTS_INSTANCING_END(MaterialPropertyMetadata)

                static float4 unity_DOTS_Sampled_C3AnimationState;
                static float4 unity_DOTS_Sampled_C3AnimationBlendSource;
                static float4 unity_DOTS_Sampled_C3AnimationTransition;
                static float4 unity_DOTS_Sampled_C3CorpseFade;
                static float4 unity_DOTS_Sampled_C3CorpseSink;

                void SetupDOTSC3MaterialPropertyCaches()
                {
                    unity_DOTS_Sampled_C3AnimationState =
                        UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(
                            float4,
                            _C3AnimationState);
                    unity_DOTS_Sampled_C3AnimationBlendSource =
                        UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(
                            float4,
                            _C3AnimationBlendSource);
                    unity_DOTS_Sampled_C3AnimationTransition =
                        UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(
                            float4,
                            _C3AnimationTransition);
                    unity_DOTS_Sampled_C3CorpseFade =
                        UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(
                            float4,
                            _C3CorpseFade);
                    unity_DOTS_Sampled_C3CorpseSink =
                        UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(
                            float4,
                            _C3CorpseSink);
                }

                #undef UNITY_SETUP_DOTS_MATERIAL_PROPERTY_CACHES
                #define UNITY_SETUP_DOTS_MATERIAL_PROPERTY_CACHES() \
                    SetupDOTSC3MaterialPropertyCaches()
                #define _C3AnimationState unity_DOTS_Sampled_C3AnimationState
                #define _C3AnimationBlendSource unity_DOTS_Sampled_C3AnimationBlendSource
                #define _C3AnimationTransition unity_DOTS_Sampled_C3AnimationTransition
                #define _C3CorpseFade unity_DOTS_Sampled_C3CorpseFade
                #define _C3CorpseSink unity_DOTS_Sampled_C3CorpseSink
            #endif

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS : NORMAL;
                float2 uv : TEXCOORD0;
                float4 boneIndices : TEXCOORD1;
                float4 boneWeights : TEXCOORD2;
                float4 markerCorners : TEXCOORD3;
                float2 markerBary : TEXCOORD4;
                float4 color : COLOR;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                float3 normalWS : TEXCOORD1;
                float2 uv : TEXCOORD2;
                half3 vertexColor : TEXCOORD4;
                float3 lightVectorWS : TEXCOORD5;
                float3 halfVectorWS : TEXCOORD6;
                float3 vertexAmbient : TEXCOORD7;
                float3 vertexDirect : TEXCOORD8;
                float3 vertexSpecular : TEXCOORD9;
                float3 eyeVectorWS : TEXCOORD10;
                float corpseAlpha : TEXCOORD11;
                UNITY_VERTEX_INPUT_INSTANCE_ID
                UNITY_VERTEX_OUTPUT_STEREO
            };

            #include "Assets/C3Presentation/C3TerrainMarkerAnimation.hlsl"

            Varyings Vertex(Attributes input)
            {
                UNITY_SETUP_INSTANCE_ID(input);
                Varyings output;
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);
                UNITY_TRANSFER_INSTANCE_ID(input, output);
                float3 positionOS;
                float3 normalOS;
                C3ApplyObjectSkinning(
                    input.positionOS.xyz,
                    input.normalOS,
                    input.boneIndices,
                    input.boneWeights,
                    _C3AnimationState,
                    _C3AnimationBlendSource,
                    _C3AnimationTransition,
                    positionOS,
                    normalOS);
                C3AnimateMarker(input.markerCorners, input.markerBary, positionOS, normalOS);
                float3 positionWS = C3DrapePosition(TransformObjectToWorld(positionOS), positionOS.y);
                VertexNormalInputs normals = GetVertexNormalInputs(normalOS);
                C3SwayTree(positionOS, positionWS, normals.normalWS);
                positionWS.y -= C3CorpseSinkDepth(_C3CorpseSink);
                C3Fly(positionWS, normals.normalWS);
                output.positionCS = TransformWorldToHClip(positionWS);
                output.positionWS = positionWS;
                output.corpseAlpha = C3CorpseAlpha(_C3CorpseFade);
                output.normalWS = normalize(normals.normalWS);
                output.uv = input.uv * _UvTransform.xy + _UvTransform.zw;
                output.vertexColor = input.color.rgb;
                float3 eyeVectorWS = normalize(
                    _WorldSpaceCameraPos - positionWS);
                output.eyeVectorWS = eyeVectorWS;
                output.lightVectorWS = normalize(
                    _C3LightVector.xyz + _WorldSpaceCameraPos - positionWS);
                output.halfVectorWS = normalize(output.lightVectorWS + eyeVectorWS);
                float diffuse = saturate(dot(output.lightVectorWS, output.normalWS));
                float specular = pow(
                    saturate(dot(output.halfVectorWS, output.normalWS)),
                    max(_Shininess, 0.0001));
                float3 vertexColor = lerp(
                    float3(1.0, 1.0, 1.0),
                    input.color.rgb * 2.5,
                    saturate(_UseVertexColor));
                output.vertexAmbient = (
                    _EmissionColor.rgb * C3SkyEmissionGain() +
                    _AmbientColor.rgb *
                        (_C3LightModelAmbient.rgb + _C3LightAmbient.rgb)) *
                    vertexColor;
                output.vertexDirect =
                    _DiffuseColor.rgb * _C3LightDiffuse.rgb * diffuse * vertexColor;
                output.vertexSpecular =
                    _SpecularColor.rgb * _C3LightSpecular.rgb * specular;
                return output;
            }

            half4 Fragment(Varyings input) : SV_Target
            {
                C3ClipMarker(input.positionCS);
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
                half4 texel = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uv);
                half surfaceAlpha = lerp(
                    _DiffuseColor.a,
                    texel.a * _DiffuseColor.a,
                    saturate(_UseTextureAlpha));
                if (_ShaderProfile > 8.5 && _ShaderProfile < 9.5)
                {
                    surfaceAlpha = 1.0h;
                }

                if (_AlphaClip > 0.5)
                {
                    clip(surfaceAlpha - _AlphaCutoff);
                }

                half3 color;
                if (_ShaderProfile > 8.5 && _ShaderProfile < 9.5)
                {
                    color = half3(1.0h, 1.0h, 1.0h);
                }
                else
                {
                    half teamMask = texel.a *
                        saturate(_UseTeamColor * _TeamColor.a);
                    color = lerp(texel.rgb, texel.rgb * _TeamColor.rgb, teamMask);
                }

                if (_NoLighting < 0.5 &&
                    !(_ShaderProfile > 8.5 && _ShaderProfile < 9.5))
                {
                    float3 interpolatedNormalWS = input.normalWS;
                    // A two-sided marker shows faces whose normals point down;
                    // the original lights the side the camera sees.
                    if (_C3MarkerSource > 0.5 &&
                        dot(interpolatedNormalWS, input.eyeVectorWS) < 0)
                        interpolatedNormalWS = -interpolatedNormalWS;
                    float3 normalWS = normalize(interpolatedNormalWS);

                    float4 shadowCoord = TransformWorldToShadowCoord(input.positionWS);
                    Light mainLight = GetMainLight(shadowCoord);
                    bool vertexLit = _ShaderProfile < 0.5 ||
                        !C3UsesShaderModel3();
                    bool pixelLit =
                        (_ShaderProfile > 0.5 && _ShaderProfile < 2.5) ||
                        (_ShaderProfile > 5.5 && _ShaderProfile < 8.5);
                    pixelLit = pixelLit && C3UsesShaderModel3();
                    float3 lightDirection = pixelLit
                        ? input.lightVectorWS
                        : normalize(_C3LightDirection.xyz);
                    float diffuse = saturate(dot(
                        lightDirection,
                        pixelLit ? interpolatedNormalWS : normalWS));
                    float3 viewDirection = normalize(
                        _WorldSpaceCameraPos - input.positionWS);
                    float3 halfDirection = pixelLit
                        ? input.halfVectorWS
                        : normalize(lightDirection + viewDirection);
                    float specular = pow(
                        saturate(dot(
                            halfDirection,
                            pixelLit ? interpolatedNormalWS : normalWS)),
                        max(_Shininess, 0.0001));
                    float3 ambient = _EmissionColor.rgb * C3SkyEmissionGain() + _AmbientColor.rgb *
                        (_C3LightModelAmbient.rgb + _C3LightAmbient.rgb);
                    float3 direct = _DiffuseColor.rgb * _C3LightDiffuse.rgb *
                        diffuse;
                    if (pixelLit)
                    {
                        half3 vertexColor = lerp(
                            half3(1.0h, 1.0h, 1.0h),
                            input.vertexColor * 2.5h,
                            saturate(_UseVertexColor));
                        ambient *= vertexColor;
                        direct *= vertexColor;
                        if (_ShaderProfile > 5.5 &&
                            _ShaderProfile < 6.5 &&
                            _UseVertexColor > 0.5)
                        {
                            ambient = max(
                                ambient,
                                lerp(0.5, ambient, _C3TreeLuminanceContrast));
                            direct = max(
                                direct,
                                lerp(0.5, direct, _C3TreeLuminanceContrast));
                        }
                    }

                    float3 rim = 0.0;
                    if ((_ShaderProfile > 1.5 && _ShaderProfile < 2.5) ||
                        (_ShaderProfile > 7.5 && _ShaderProfile < 8.5))
                    {
                        half facing = saturate(dot(
                            pixelLit ? input.eyeVectorWS : viewDirection,
                            pixelLit ? interpolatedNormalWS : normalWS));
                        half edge = pow(
                            1.0h - facing,
                            log2(0.1h) / log2(0.5h));
                        rim = max(0.1h, 4.0h * edge) * 0.2h;
                    }

                    float3 additive = _SpecularColor.rgb * _C3LightSpecular.rgb *
                        specular;
                    float3 stages = saturate(_C3LightingStages.xyz);
                    additive *= stages.z * (vertexLit || pixelLit ? 1.0 : 0.0);
                    float3 lighting = C3AmbientStageTerm(ambient) * stages.x +
                        direct * stages.y + rim * saturate(_C3RimStage);
                    if (vertexLit)
                    {
                        lighting = C3AmbientStageTerm(input.vertexAmbient) * stages.x +
                            input.vertexDirect * stages.y;
                        additive = input.vertexSpecular * stages.z;
                    }

                    half3 albedo = color;
                    color = lerp(
                        color,
                        color * lighting + additive,
                        saturate(stages.x + stages.y + stages.z));
                    color *= lerp(
                        half3(1.0h, 1.0h, 1.0h),
                        C3ShadowTint(mainLight.shadowAttenuation),
                        saturate(_ReceiveShadows * _C3LightingStages.w));
                    // Half as much on troops and buildings as on the ground:
                    // the flash shows in what it lights around the ranks,
                    // and a rank never glows by itself.
                    color += albedo * C3ShotLight(input.positionWS, normalWS) * 0.5h;
                    #if defined(C3_MARKER_OVERLAY)
                    color /= _C3MarkerToneGain > 0.0 ? _C3MarkerToneGain : 1.0;
                    // A marker keeps its daylight look at night and under
                    // overcast.
                    color /= max(C3SkyLightGain(), 0.05h);
                    #endif
                }

                color = lerp(color, C3EdgeMistColor(), C3EdgeMistAmount(input.positionWS));
                return half4(color, surfaceAlpha * input.corpseAlpha * _ObjectOpacity);
            }
            ENDHLSL
        }

        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode" = "ShadowCaster" }

            ZWrite On
            ZTest LEqual
            ColorMask 0
            Cull [_Cull]

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex ShadowVertex
            #pragma fragment ShadowFragment
            #pragma multi_compile_instancing
            #pragma multi_compile _ DOTS_INSTANCING_ON
            #pragma multi_compile_vertex _ _CASTING_PUNCTUAL_LIGHT_SHADOW

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Shadows.hlsl"

            TEXTURE2D(_BaseMap);
            SAMPLER(sampler_BaseMap);
            TEXTURE2D(_C3BonePoses);

            CBUFFER_START(UnityPerMaterial)
                float _C3Drape;
                float _C3DrapeLift;
                float _C3MarkerSource;
                float _C3MarkerFloor;
                float4 _C3MarkerRow0;
                float4 _C3MarkerRow1;
                float4 _C3MarkerRow2;
                float4 _C3MarkerRow3;
                float4 _C3MarkerState;
                float4 _TeamColor;
                float4 _UvTransform;
                float4 _AmbientColor;
                float4 _DiffuseColor;
                float4 _EmissionColor;
                float4 _SpecularColor;
                float _Shininess;
                float _UseTeamColor;
                float _UseVertexColor;
                float _UseTextureAlpha;
                float _NoLighting;
                float _ShaderProfile;
                float _C3TreeSwayMode;
                float _ReceiveShadows;
                float _AlphaClip;
                float _AlphaCutoff;
                float _ObjectOpacity;
                float _CastShadows;
                float _C3SkinEnabled;
                float _C3AnimationPhase;
                float4 _C3Flight;
                float4 _C3FlightTrack;
                float4 _C3FlightForward;
                float4 _C3AnimationSequence;
                float4 _C3AnimationInfo;
                float4 _C3AnimationState;
                float4 _C3AnimationBlendSource;
                float4 _C3AnimationTransition;
                float4 _C3CorpseFade;
                float4 _C3CorpseSink;
            CBUFFER_END
            #define C3_DRAPE_MATERIAL_BUFFER
            #include "Assets/C3Presentation/C3TerrainSurface.hlsl"

            #include "Assets/C3Objects/C3ObjectSkinning.hlsl"
            #include "Assets/C3Objects/C3TreeSway.hlsl"

            #ifdef UNITY_DOTS_INSTANCING_ENABLED
                UNITY_DOTS_INSTANCING_START(MaterialPropertyMetadata)
                    UNITY_DOTS_INSTANCED_PROP(float4, _C3AnimationState)
                    UNITY_DOTS_INSTANCED_PROP(float4, _C3AnimationBlendSource)
                    UNITY_DOTS_INSTANCED_PROP(float4, _C3AnimationTransition)
                    UNITY_DOTS_INSTANCED_PROP(float4, _C3CorpseFade)
                    UNITY_DOTS_INSTANCED_PROP(float4, _C3CorpseSink)
                UNITY_DOTS_INSTANCING_END(MaterialPropertyMetadata)

                static float4 unity_DOTS_Sampled_C3AnimationState;
                static float4 unity_DOTS_Sampled_C3AnimationBlendSource;
                static float4 unity_DOTS_Sampled_C3AnimationTransition;
                static float4 unity_DOTS_Sampled_C3CorpseFade;
                static float4 unity_DOTS_Sampled_C3CorpseSink;

                void SetupDOTSC3MaterialPropertyCaches()
                {
                    unity_DOTS_Sampled_C3AnimationState =
                        UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(
                            float4,
                            _C3AnimationState);
                    unity_DOTS_Sampled_C3AnimationBlendSource =
                        UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(
                            float4,
                            _C3AnimationBlendSource);
                    unity_DOTS_Sampled_C3AnimationTransition =
                        UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(
                            float4,
                            _C3AnimationTransition);
                    unity_DOTS_Sampled_C3CorpseFade =
                        UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(
                            float4,
                            _C3CorpseFade);
                    unity_DOTS_Sampled_C3CorpseSink =
                        UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(
                            float4,
                            _C3CorpseSink);
                }

                #undef UNITY_SETUP_DOTS_MATERIAL_PROPERTY_CACHES
                #define UNITY_SETUP_DOTS_MATERIAL_PROPERTY_CACHES() \
                    SetupDOTSC3MaterialPropertyCaches()
                #define _C3AnimationState unity_DOTS_Sampled_C3AnimationState
                #define _C3AnimationBlendSource unity_DOTS_Sampled_C3AnimationBlendSource
                #define _C3AnimationTransition unity_DOTS_Sampled_C3AnimationTransition
                #define _C3CorpseFade unity_DOTS_Sampled_C3CorpseFade
                #define _C3CorpseSink unity_DOTS_Sampled_C3CorpseSink
            #endif

            float3 _LightDirection;
            float3 _LightPosition;

            struct ShadowAttributes
            {
                float4 positionOS : POSITION;
                float3 normalOS : NORMAL;
                float2 uv : TEXCOORD0;
                float4 boneIndices : TEXCOORD1;
                float4 boneWeights : TEXCOORD2;
                float4 markerCorners : TEXCOORD3;
                float2 markerBary : TEXCOORD4;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct ShadowVaryings
            {
                float4 positionCS : SV_POSITION;
                float2 uv : TEXCOORD0;
                float corpseAlpha : TEXCOORD1;
            };

            #include "Assets/C3Presentation/C3TerrainMarkerAnimation.hlsl"

            ShadowVaryings ShadowVertex(ShadowAttributes input)
            {
                UNITY_SETUP_INSTANCE_ID(input);
                ShadowVaryings output;
                float3 positionOS;
                float3 normalOS;
                C3ApplyObjectSkinning(
                    input.positionOS.xyz,
                    input.normalOS,
                    input.boneIndices,
                    input.boneWeights,
                    _C3AnimationState,
                    _C3AnimationBlendSource,
                    _C3AnimationTransition,
                    positionOS,
                    normalOS);
                C3AnimateMarker(input.markerCorners, input.markerBary, positionOS, normalOS);

                float3 positionWS = C3DrapePosition(TransformObjectToWorld(positionOS), positionOS.y);
                float3 normalWS = TransformObjectToWorldNormal(normalOS);
                C3SwayTree(positionOS, positionWS, normalWS);
                positionWS.y -= C3CorpseSinkDepth(_C3CorpseSink);
                C3Fly(positionWS, normalWS);
                #if _CASTING_PUNCTUAL_LIGHT_SHADOW
                    float3 lightDirectionWS = normalize(_LightPosition - positionWS);
                #else
                    float3 lightDirectionWS = _LightDirection;
                #endif
                output.positionCS = TransformWorldToHClip(
                    ApplyShadowBias(positionWS, normalWS, lightDirectionWS));
                output.positionCS = ApplyShadowClamping(output.positionCS);
                output.uv = input.uv * _UvTransform.xy + _UvTransform.zw;
                output.corpseAlpha = C3CorpseAlpha(_C3CorpseFade);
                return output;
            }

            half4 ShadowFragment(ShadowVaryings input) : SV_Target
            {
                clip(_CastShadows - 0.5);
                // A fading corpse's shadow thins with it in a screen-door
                // pattern; the shadow map has no blending.
                clip(input.corpseAlpha - frac(52.9829189 * frac(dot(input.positionCS.xy,
                    float2(0.06711056, 0.00583715)))));
                if (_AlphaClip > 0.5)
                {
                    half texelAlpha = SAMPLE_TEXTURE2D(
                        _BaseMap,
                        sampler_BaseMap,
                        input.uv).a;
                    half surfaceAlpha = lerp(
                        _DiffuseColor.a,
                        texelAlpha * _DiffuseColor.a,
                        saturate(_UseTextureAlpha));
                    clip(surfaceAlpha - _AlphaCutoff);
                }

                return 0;
            }
            ENDHLSL
        }
    }
}
