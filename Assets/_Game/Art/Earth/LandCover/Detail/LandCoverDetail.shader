Shader "WARFRONT/Land Cover 1960"
{
    Properties
    {
        [MainTexture] _BaseMap("World overview", 2D) = "white" {}
        [NoScaleOffset] _BlockIndex("Geographic block index", 2D) = "black" {}
        [NoScaleOffset] _ClassBlocks("Packed land cover classes", 2D) = "black" {}
        [NoScaleOffset] _ClassPalette("Land cover colours", 2D) = "white" {}
        [NoScaleOffset] _MapOverlay("QGIS overlays", 2D) = "black" {}
        [HideInInspector] _MapOverlayEnabled("QGIS overlays enabled", Float) = 0
    }
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "RenderType"="Opaque" "Queue"="Geometry" }
        Pass
        {
            Name "LandCover"
            Tags { "LightMode"="SRPDefaultUnlit" }
            HLSLPROGRAM
            #pragma target 3.5
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile _ LOD_FADE_CROSSFADE
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #if defined(LOD_FADE_CROSSFADE)
                #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/LODCrossFade.hlsl"
            #endif

            TEXTURE2D(_BaseMap);      SAMPLER(sampler_BaseMap);
            TEXTURE2D(_BlockIndex);   SAMPLER(sampler_BlockIndex);
            TEXTURE2D(_ClassBlocks);  SAMPLER(sampler_ClassBlocks);
            TEXTURE2D(_ClassPalette); SAMPLER(sampler_ClassPalette);
            TEXTURE2D(_MapOverlay); SAMPLER(sampler_MapOverlay);
            CBUFFER_START(UnityPerMaterial)
                float _MapOverlayEnabled;
                float4 _BaseMap_ST;
                float4 _BlockIndex_TexelSize;
                float4 _ClassBlocks_TexelSize;
            CBUFFER_END

            static const int2 SourceSize = int2(36000, 18000);
            static const float2 MapSize = float2(163840.0, 81920.0);

            struct Varyings { float4 positionCS : SV_POSITION; float2 uv : TEXCOORD0; };

            Varyings Vert(float4 positionOS : POSITION, float2 uv : TEXCOORD0)
            {
                Varyings output;
                output.positionCS = TransformObjectToHClip(positionOS.xyz);
                output.uv = TRANSFORM_TEX(uv, _BaseMap);
                return output;
            }

            // Both PNG data tables use north-first file rows and point-sampled linear bytes.
            float2 DataUV(uint2 pixel, float2 texelSize)
            {
                float2 uv = (float2(pixel) + 0.5) * texelSize;
                return float2(uv.x, 1.0 - uv.y);
            }

            uint ReadClass(int2 pixel)
            {
                pixel.x = (pixel.x + SourceSize.x) % SourceSize.x;
                pixel.y = clamp(pixel.y, 0, SourceSize.y - 1);
                uint2 p = (uint2)pixel;
                float2 blockUV = DataUV(p >> 3, _BlockIndex_TexelSize.xy);
                uint3 address = (uint3)round(SAMPLE_TEXTURE2D_LOD(_BlockIndex, sampler_BlockIndex, blockUV, 0).rgb * 255.0);
                uint block = address.r | (address.g << 8) | (address.b << 16);
                uint row = block * 8u + (p.y & 7u);
                uint atlasWidth = (uint)_ClassBlocks_TexelSize.z;
                float2 rowUV = DataUV(uint2(row % atlasWidth, row / atlasWidth), _ClassBlocks_TexelSize.xy);
                uint4 packed = (uint4)round(SAMPLE_TEXTURE2D_LOD(_ClassBlocks, sampler_ClassBlocks, rowUV, 0) * 255.0);
                return (packed[(p.x & 7u) >> 1u] >> ((p.x & 1u)*4u)) & 15u;
            }

            half3 Swatch(uint code)
            {
                return SAMPLE_TEXTURE2D_LOD(_ClassPalette, sampler_ClassPalette, float2((code + 0.5)/16.0, 0.5), 0).rgb;
            }

            half3 DetailedColour(float2 uv, float footprint)
            {
                // Address the centre of the virtual texel before reconstructing its label.
                float2 northUV = float2(frac(uv.x), 1.0 - saturate(uv.y));
                float2 cell = min(floor(northUV * MapSize), MapSize - 1.0);
                float2 source = (cell + 0.5) * (float2(SourceSize) / MapSize) - 0.5;
                int2 centre = (int2)floor(source + 0.5);
                float2 t = source - float2(centre) + 0.5;
                float2 lower = 0.5 * (1.0 - t) * (1.0 - t);
                float2 upper = 0.5 * t * t;
                float2 middle = 1.0 - lower - upper;
                float3 wx = float3(lower.x, middle.x, upper.x);
                float3 wy = float3(lower.y, middle.y, upper.y);
                int2 neighbour = int2(t.x < 0.5 ? -1 : 1, t.y < 0.5 ? -1 : 1);
                uint4 candidates = uint4(ReadClass(centre), ReadClass(centre + int2(neighbour.x,0)),
                                         ReadClass(centre + int2(0,neighbour.y)), ReadClass(centre + neighbour));
                // The four nearest centres carry at least 76.5% of the quadratic kernel.
                // A class absent from all four cannot beat the nearest centre (weight >= 25%).
                if (all(candidates == candidates.x)) return Swatch(candidates.x);
                float4 votes = 0;
                [unroll] for (int y = 0; y < 3; y++)
                {
                    [unroll] for (int x = 0; x < 3; x++)
                    {
                        uint c = ReadClass(centre + int2(x-1,y-1));
                        votes += float4(candidates.x == c, candidates.y == c, candidates.z == c, candidates.w == c) * wx[x] * wy[y];
                    }
                }
                float first = -1.0, second = -1.0;
                uint winner = candidates.x, runner = candidates.x;
                [unroll] for (int i = 0; i < 4; i++)
                {
                    uint c = candidates[i];
                    if ((i > 0 && c == candidates.x) || (i > 1 && c == candidates.y) || (i > 2 && c == candidates.z)) continue;
                    if (votes[i] > first) { second = first; runner = winner; first = votes[i]; winner = c; }
                    else if (votes[i] > second) { second = votes[i]; runner = c; }
                }
                float feather = clamp(footprint * 0.55, 0.10, 0.32);
                return lerp(Swatch(runner), Swatch(winner), smoothstep(-feather, feather, first-second));
            }

            half4 Frag(Varyings input) : SV_Target
            {
                #ifdef LOD_FADE_CROSSFADE
                    LODFadeCrossFade(input.positionCS);
                #endif
                float2 sourceUV = input.uv * float2(SourceSize);
                float footprint = max(length(ddx(sourceUV)), length(ddy(sourceUV)));
                half3 overview = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uv).rgb;
                half3 colour = overview;
                if (footprint < 3.0)
                    colour = lerp(DetailedColour(input.uv, footprint), overview, smoothstep(0.9, 3.0, footprint));
                if (_MapOverlayEnabled > 0.5)
                {
                    half4 mapOverlay = SAMPLE_TEXTURE2D(_MapOverlay, sampler_MapOverlay, input.uv);
                    colour = mapOverlay.rgb + colour * (1 - mapOverlay.a);
                }
                return half4(colour, 1);
            }
            ENDHLSL
        }
    }
}
