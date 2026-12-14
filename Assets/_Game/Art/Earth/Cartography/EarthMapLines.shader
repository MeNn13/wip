Shader "WARFRONT/Earth Map Lines"
{
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "RenderType"="Transparent" "Queue"="Transparent-20" }
        Pass
        {
            Name "Cartography"
            Tags { "LightMode"="SRPDefaultUnlit" }
            Cull Off
            ZWrite Off
            ZTest LEqual
            Blend SrcAlpha OneMinusSrcAlpha

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment Frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Color.hlsl"

            StructuredBuffer<float3> _MapSurface;
            StructuredBuffer<uint> _MapSegments;
            StructuredBuffer<uint2> _MapBlocks;
            float4x4 _MapLocalToWorld;
            float4 _MapCameraAndAltitude;
            float4 _MapStyles[17];

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                noperspective float2 alongAcross : TEXCOORD0;
                noperspective float2 bisectors : TEXCOORD1;
                nointerpolation float4 lengthPhase : TEXCOORD2;
                nointerpolation float4 style : TEXCOORD3;
                nointerpolation uint kind : TEXCOORD4;
            };

            // Треугольники совпадают с EarthGridImporter. Координаты отсчитываются от северо-запада.
            float3 SurfacePosition(uint2 tile, uint packed)
            {
                uint2 pointUV = uint2(packed & 65535u, packed >> 16u);
                uint2 grid = min(tile * 20u + pointUV / 3000u, uint2(1439u, 719u));
                float2 f = float2(tile * 60000u + pointUV - grid * 3000u) / 3000.0;
                uint a = grid.y * 1441u + grid.x;
                float3 east = _MapSurface[a + 1u];
                float3 south = _MapSurface[a + 1441u];
                if (f.x + f.y <= 1.0)
                    return (1.0 - f.x - f.y) * _MapSurface[a] + f.x * east + f.y * south;
                return (f.x + f.y - 1.0) * _MapSurface[a + 1442u] + (1.0 - f.x) * south + (1.0 - f.y) * east;
            }

            float4 ProjectMap(float3 pointOS)
            {
                return mul(UNITY_MATRIX_VP, mul(_MapLocalToWorld, float4(pointOS, 1)));
            }

            float2 Pixels(float4 p)
            {
                return p.xy / max(p.w, 1e-6) * (_ScaledScreenParams.xy * 0.5);
            }

            float2 UnitDirection(float2 v)
            {
                return v * rsqrt(max(dot(v, v), 1e-12));
            }

            Varyings Vert(uint vertexId : SV_VertexID)
            {
                Varyings output = (Varyings)0;
                output.positionCS.w = 1.0;
                uint segment = vertexId / 6u;
                uint2 block = _MapBlocks[segment >> 6u];
                uint lane = segment & 63u;
                if (lane >= (block.y >> 24u))
                    return output;

                uint2 tile = uint2(block.y & 255u, (block.y >> 8u) & 255u);
                uint kind = (block.y >> 16u) & 255u;
                uint address = 3u * (block.x + lane);
                float3 startOS = SurfacePosition(tile, _MapSegments[address]);
                float3 endOS = SurfacePosition(tile, _MapSegments[address + 1u]);
                uint flags = _MapSegments[address + 2u];
                float3 mid = 0.5 * (startOS + endOS);
                float3 ellipsoidNormal = normalize(mid * float3(1.0, 1.00674, 1.0));
                float facing = dot(ellipsoidNormal, normalize(_MapCameraAndAltitude.xyz - mid));
                if (facing <= 0.0)
                    return output;

                float4 startCS = ProjectMap(startOS);
                float4 endCS = ProjectMap(endOS);
                float2 a = Pixels(startCS);
                float2 b = Pixels(endCS);
                float pixelLength = length(b - a);
                if (pixelLength < 0.0001)
                    return output;
                float2 axis = (b - a) / pixelLength;
                float2 normal = float2(-axis.y, axis.x);

                float4 style = _MapStyles[kind];
                float pixelScale = clamp(_ScaledScreenParams.y / 1080.0, 0.85, 2.0);
                style.x *= 0.5 * pixelScale;
                style.w *= pixelScale;
                style.y *= smoothstep(0.0, 0.14, facing);
                bool railway = kind == 5u || kind == 6u;
                float outer = style.x + style.w + (railway ? 1.65 * pixelScale * style.z : 0.0);
                float margin = outer + 1.0;
                uint corner = vertexId % 6u;
                bool last = corner == 1u || corner == 2u || corner == 4u;
                float side = (corner == 2u || corner >= 4u) ? 1.0 : -1.0;
                float along = last ? margin : -margin;
                float2 offset = along * axis + (side * margin) * normal;
                float4 positionCS = last ? endCS : startCS;
                positionCS.xy += offset * (2.0 / _ScaledScreenParams.xy) * positionCS.w;

                // Сдвиг на величину порядка пикселя по глубине убирает мерцание на наклонной поверхности.
                float bias = _ProjectionParams.y * (2.5 * margin / _ScaledScreenParams.y);
                #if UNITY_REVERSED_Z
                    positionCS.z += bias;
                #else
                    positionCS.z -= bias;
                #endif
                output.positionCS = positionCS;
                output.alongAcross = float2(last ? pixelLength + margin : -margin, side * margin);
                output.style = style;
                output.kind = kind;
                output.lengthPhase = float4(pixelLength, float(flags & 0x3fffffffu),
                    length(endOS - startOS) * 6378137.0, pixelScale);

                // Соседние круглые отрезки делят стык по биссектрисе и не затемняют друг друга.
                float2 screen = (last ? b : a) + offset;
                output.bisectors = 1.0;
                if ((flags & 0x40000000u) != 0u)
                {
                    float2 previous = Pixels(ProjectMap(SurfacePosition(tile, _MapSegments[address - 3u])));
                    output.bisectors.x = dot(screen - a, axis + UnitDirection(a - previous));
                }
                if ((flags & 0x80000000u) != 0u)
                {
                    float2 following = Pixels(ProjectMap(SurfacePosition(tile, _MapSegments[address + 4u])));
                    output.bisectors.y = dot(b - screen, axis + UnitDirection(following - b));
                }
                return output;
            }

            half3 Pigment(uint kind, float close)
            {
                half3 rgb = half3(71, 102, 117);
                if (kind == 2u || kind == 16u) rgb = lerp(half3(134, 95, 67), half3(108, 72, 49), close);
                if (kind == 3u) rgb = lerp(half3(115, 77, 52), half3(92, 56, 35), close);
                if (kind == 4u) rgb = half3(156, 108, 65);
                if (kind == 5u || kind == 6u) rgb = half3(64, 59, 57);
                if (kind >= 7u && kind <= 9u) rgb = half3(52, 107, 141);
                if (kind == 10u) rgb = half3(103, 87, 79);
                if (kind == 11u) rgb = lerp(half3(60, 55, 55), half3(147, 63, 45), close);
                if (kind == 12u) rgb = half3(113, 84, 55);
                if (kind == 13u) rgb = half3(56, 88, 52);
                if (kind == 14u || kind == 15u) rgb = half3(118, 57, 43);
                rgb *= 1.0h / 255.0h;
                #if !defined(UNITY_COLORSPACE_GAMMA)
                    rgb = SRGBToLinear(rgb);
                #endif
                return rgb;
            }

            half4 Frag(Varyings input) : SV_Target
            {
                clip(min(input.bisectors.x, input.bisectors.y));
                float along = input.alongAcross.x;
                float across = abs(input.alongAcross.y);
                float lengthPx = input.lengthPhase.x;
                float beyond = max(max(-along, along - lengthPx), 0.0);
                float d = length(float2(beyond, across));
                float radius = input.style.x;
                float edge = input.style.w;
                float detail = input.style.z;
                float phase = input.lengthPhase.y + saturate(along / lengthPx) * input.lengthPhase.z;
                float metresPerPixel = max(input.lengthPhase.z / lengthPx, 0.001);
                uint kind = input.kind;
                float core = saturate(radius + 0.5 - d);
                if (kind == 5u || kind == 6u)
                {
                    float tie = abs(frac(phase / 1250.0 + 0.5) - 0.5) * 1250.0 / metresPerPixel;
                    float tieAlpha = saturate(1.05 - tie) * saturate(radius + 1.65 * input.lengthPhase.w + 0.5 - d);
                    core = max(core, detail * tieAlpha);
                }
                if (kind == 4u || kind == 10u)
                {
                    float dash = abs(frac(phase / 2000.0 + 0.5) - 0.5);
                    float stroke = saturate((0.3 - dash) * 2000.0 / metresPerPixel + 0.5);
                    core *= lerp(1.0, stroke, detail);
                }
                half3 ink = Pigment(kind, detail);
                float halo = edge > 0.0 ? saturate(radius + edge + 0.5 - d) : 0.0;
                half3 paper = half3(0.93h, 0.89h, 0.79h);
                #if !defined(UNITY_COLORSPACE_GAMMA)
                    paper = SRGBToLinear(paper);
                #endif
                float rim = (1.0 - core) * halo * (kind == 11u ? 0.78 : 0.55);
                float opacity = core + rim;
                half3 colour = (ink * core + paper * rim) / max(opacity, 0.0001);
                return half4(colour, opacity * input.style.y);
            }
            ENDHLSL
        }
    }
}
