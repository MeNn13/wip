Shader "WARFRONT/Cartographic Earth"
{
    Properties
    {
        [NoScaleOffset] _Overview ("Мировое покрытие", 2D) = "black" {}
        [NoScaleOffset] _Palette ("Цвета стран", 2D) = "white" {}
        [HideInInspector] _Tiles ("Тайлы", 2DArray) = "" {}
        [HideInInspector] _Directory ("Индекс", 2D) = "black" {}
        [HideInInspector] _Streaming ("Детализация", Float) = 0
        [HideInInspector] _MapMode ("Режим", Float) = 0
        [HideInInspector] _ShowSymbols ("Условные знаки", Float) = 1
    }
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "RenderType"="Opaque" "Queue"="Geometry" }
        Pass
        {
            Name "Cartography"
            Tags { "LightMode"="SRPDefaultUnlit" }
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile _ LOD_FADE_CROSSFADE
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Color.hlsl"
            #if defined(LOD_FADE_CROSSFADE)
                #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/LODCrossFade.hlsl"
            #endif

            TEXTURE2D(_Overview);
            TEXTURE2D(_Palette);
            TEXTURE2D(_Directory);
            TEXTURE2D_ARRAY(_Tiles);
            CBUFFER_START(UnityPerMaterial)
                float _Streaming;
                float _MapMode;
                float _ShowSymbols;
            CBUFFER_END

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv : TEXCOORD0;
                float3 localPosition : TEXCOORD1;
            };

            Varyings Vert(float4 positionOS : POSITION, float2 uv : TEXCOORD0)
            {
                Varyings output;
                output.positionCS = TransformObjectToHClip(positionOS.xyz);
                output.localPosition = positionOS.xyz;
                output.uv = float2(uv.x, 1.0 - uv.y);
                return output;
            }

            float Hash(float2 p)
            {
                float3 q = frac(p.xyx * float3(.1031, .1030, .0973));
                q += dot(q, q.yzx + 33.33);
                return frac((q.x + q.y) * q.z);
            }

            float Noise(float2 p)
            {
                float2 cell = floor(p);
                float2 f = frac(p);
                f *= f * (3 - 2 * f);
                return lerp(lerp(Hash(cell), Hash(cell + float2(1,0)), f.x),
                            lerp(Hash(cell + float2(0,1)), Hash(cell + 1), f.x), f.y);
            }

            // Выборка в центре ячейки. Индексы владений и типов местности интерполировать нельзя.
            float4 ReadMap(int2 p, int slice)
            {
                if (slice < 0)
                {
                    p.x = (p.x + 7200) % 7200;
                    p.y = clamp(3599 - p.y, 0, 3599);
                    return LOAD_TEXTURE2D(_Overview, p);
                }
                return LOAD_TEXTURE2D_ARRAY(_Tiles, p, slice);
            }

            float3 Weather(uint k, float3 paper)
            {
                if (k == 2) return float3(.46,.69,.79);
                if (k == 3) return float3(.28,.46,.66);
                if (k == 4) return float3(.92,.95,.97);
                if (k == 5) return float3(.60,.54,.73);
                if (k == 6) return float3(.82,.57,.29);
                return paper;
            }

            struct Ink
            {
                float3 color;
                float forest;
                float marsh;
                float ground;
            };

            Ink Decode(float4 raw, float nearView)
            {
                uint4 v = (uint4)round(raw * 255);
                uint cover = v.g & 7;
                uint relief = (v.g >> 3) & 3;
                uint urban = v.g >> 6;
                uint soil = (v.b >> 3) & 3;
                uint lake = (v.b >> 5) & 3;
                bool ice = (v.b & 128) != 0;
                bool dry = v.r > 0 && lake == 0;
                float marsh = (v.g >> 5) & 1;
                float3 tint = LOAD_TEXTURE2D(_Palette, int2(v.r, 0)).rgb;
                float3 paper = float3(.917,.897,.820);
                tint = lerp(tint, dot(tint, float3(.28,.58,.14)).xxx, .15);
                float3 country = lerp(paper, tint, .735 - .30 * nearView);
                float3 c = _MapMode < .5 ? country : paper;
                float3 terrain = relief == 3 ? float3(.594,.451,.359) : float3(.876,.728,.456);

                float density = cover == 2 ? .31 : (cover == 3 ? .80 : (cover == 4 ? 1 : 0));
                float3 woodland = cover == 4 ? float3(.205,.399,.296) :
                                  (cover == 3 ? float3(.365,.513,.310) : float3(.588,.650,.387));
                if (cover >= 2)
                {
                    float coverage = cover == 2 ? .62 : .86;
                    c = lerp(c, woodland, coverage * (_MapMode < .5 ? lerp(.125,.70,nearView) : .82));
                }
                if (soil == 2 && cover == 1)
                    c = lerp(c, float3(.90,.77,.53), nearView*.24);
                c = lerp(c, float3(.36,.58,.555), marsh * (.19 + .37*nearView));
                // Оттенок рельефа сохраняется по обе стороны опушки.
                if (relief > 1)
                {
                    float strength = _MapMode < .5 ? .062 + nearView*.39 : .52;
                    c = lerp(c, terrain, strength * (relief == 3 ? 1 : .85));
                }
                if (ice) c = lerp(country, float3(.940,.955,.934), .82);
                if (_MapMode > 1.5 && _MapMode < 2.5 && !ice)
                {
                    float3 earth = soil == 2 ? float3(.873,.704,.397) :
                                  (soil == 3 ? float3(.704,.434,.34) : float3(.824,.81,.706));
                    c = lerp(c, earth, .84);
                }
                if (relief > 1 && !ice)
                    c += (raw.a - 128.0/255.0) * (_MapMode > 1.5 ? .12 : .12 + .29 * nearView);
                float building = (urban == 1 ? .47 : (urban == 2 ? .62 : .70)) * smoothstep(.02,.74,nearView);
                if (urban > 0)
                    c = lerp(c, float3(.689,.329,.248), building);
                if (!dry)
                    c = lake > 0 ? float3(.552,.688,.744) : float3(.705,.795,.844);
                if (_MapMode > 2.5)
                    c = lerp(c, Weather(v.b & 7, dry ? paper : float3(.67,.75,.78)), .76);

                Ink result;
                result.color = c;
                result.forest = dry && urban == 0 ? density : 0;
                result.marsh = dry && urban == 0 ? marsh : 0;
                result.ground = dry ? 1 : 0;
                return result;
            }

            Ink MixInk(Ink x, Ink y, float t)
            {
                Ink a;
                a.color = lerp(x.color, y.color, t);
                a.forest = lerp(x.forest, y.forest, t);
                a.marsh = lerp(x.marsh, y.marsh, t);
                a.ground = lerp(x.ground, y.ground, t);
                return a;
            }

            Ink SampleInk(float2 xy, int slice, float nearView)
            {
                int2 p = (int2)floor(xy - .5);
                float2 f = frac(xy - .5);
                Ink a = Decode(ReadMap(p,slice),nearView);
                Ink b = Decode(ReadMap(p+int2(1,0),slice),nearView);
                Ink c = Decode(ReadMap(p+int2(0,1),slice),nearView);
                Ink d = Decode(ReadMap(p+1,slice),nearView);
                return MixInk(MixInk(a,b,f.x), MixInk(c,d,f.x), f.y);
            }

            // Два дополнительных ряда с каждой стороны обеспечивают общий край соседних тайлов.
            float2 Page(float2 uv, int2 count, int rowOffset, out float2 location)
            {
                float2 p = min(uv * count, float2(count) - .0001);
                int2 address = (int2)floor(p) + int2(0, rowOffset);
                location = frac(p) * 720 + 2;
                float2 entry = LOAD_TEXTURE2D(_Directory, address).rg;
                return float2(round(entry.x*255) - 1, entry.y);
            }

            float Stamps(float2 world, float coverage, float marsh, float detail)
            {
                float latCell = floor(world.y / 3.1);
                float cosLat = sin((latCell+.5)*3.1*3.14159265/20000);
                float columns = max(1, round(11428 * cosLat));
                float2 p = float2(world.x * columns / 40000, world.y / 3.1);
                float2 cell = floor(p);
                float2 f = frac(p) - .5;
                f -= (float2(Hash(cell),Hash(cell+29.7)) - .5) * .41;
                float width = max(.019, fwidth(p.y)*.57);
                // Ствол и единая крона леса, тройная крона джунглей, осока болота.
                float trunk = max(abs(f.x)-.020,abs(f.y-.148)-.075);
                float crown = length((f+float2(0,.039))*float2(1.1,.94))-.137;
                float jungle = min(length(f + float2(0,.12))-.091,
                                   length(float2(abs(f.x)-.09,f.y+.023))-.094);
                float forestGlyph = min(abs(coverage > .92 ? jungle : crown)-.025,trunk);
                float reeds = min(max(abs(f.y-.11)-.017,abs(f.x)-.102),
                                  max(abs(f.y-.025)-.017,abs(f.x)-.20));
                reeds = min(reeds, max(abs(abs(f.x)+f.y*.51)-.017,abs(f.y+.06)-.077));
                reeds = min(reeds, max(abs(f.x)-.018,abs(f.y+.085)-.11));
                float ink = marsh > .75 ? reeds : forestGlyph;
                float present = step(Hash(cell+18.1), max(coverage*.8,marsh*.63));
                return present * (1 - smoothstep(-width,width,ink)) * detail;
            }

            half4 Frag(Varyings input) : SV_Target
            {
                #ifdef LOD_FADE_CROSSFADE
                    LODFadeCrossFade(input.positionCS);
                #endif
                float3 eye = TransformWorldToObject(_WorldSpaceCameraPos);
                float alt = max(.001, length(eye) - 1);
                float local = 1 - smoothstep(.055, .59, alt);
                float2 uv = saturate(input.uv);
                float2 midXY = 0, closeXY = 0;
                float2 midPage = float2(-1,0), closePage = float2(-1,0);
                if (_Streaming > .5 && alt < .96)
                {
                    midPage = Page(uv,int2(30,15),0,midXY);
                    midPage.y *= 1 - smoothstep(.43,.88,alt);
                    if (alt < .26)
                    {
                        closePage = Page(uv,int2(120,60),15,closeXY);
                        closePage.y *= 1 - smoothstep(.105,.235,alt);
                    }
                }
                Ink map;
                if (closePage.y >= .999)
                    map = SampleInk(closeXY,(int)closePage.x,local);
                else
                {
                    if (midPage.y >= .999)
                        map = SampleInk(midXY,(int)midPage.x,local);
                    else
                    {
                        map = SampleInk(uv*float2(7200,3600),-1,local);
                        if (midPage.y > 0)
                            map = MixInk(map,SampleInk(midXY,(int)midPage.x,local),midPage.y);
                    }
                    if (closePage.y > 0)
                        map = MixInk(map,SampleInk(closeXY,(int)closePage.x,local),closePage.y);
                }

                float3 c = map.color;
                float2 paper = uv * float2(40000,20000);
                float3 spherePos = normalize(input.localPosition);
                float pole = smoothstep(.91,.993,abs(spherePos.y));
                float2 polarPlane = spherePos.xz * 6378;
                float fiber = lerp(Noise(paper*.045), Noise(polarPlane*.045), pole) - .5;
                float fine = lerp(Noise(paper*.443),Noise(polarPlane*.443),pole) - .5;
                float grain = Hash(floor(input.positionCS.xy)) - .5;
                float aa = max(fwidth(paper.x), fwidth(paper.y));
                float paperTexture = fiber*.023 + fine*.016*saturate(1.7-aa) + grain*.020;
                float2 seaUV = uv*float2(7200,3600);
                float wave = seaUV.x + seaUV.y;
                float stripe = .5 + .5*cos(wave*6.2831853);
                float hatching = lerp(.5,stripe,(1-pole)*(1-smoothstep(.22,.62,fwidth(wave))));
                float ocean = .5*(Noise(spherePos.xz*103)+Noise(spherePos.xy*103));
                c += paperTexture + (1-map.ground)*((hatching-.5)*.032 + (ocean-.5)*.051);
                float detail = _ShowSymbols * (1-smoothstep(.05,.145,alt)) * (1-smoothstep(.25,.58,aa));
                if (_MapMode < 1.5 && detail > .001 && closePage.y > .95 && max(map.forest,map.marsh) > .1)
                {
                    float ink = Stamps(paper,map.forest,map.marsh,detail);
                    float cosLat = max(.2, sin(uv.y*3.14159265));
                    float2 r = float2(2.4/cosLat,2.4);
                    float2 hi = min(closeXY + r,723);
                    float2 lo = max(closeXY - r,0);
                    // Убираем знаки на кромках разных классов, у воды и в застройке.
                    uint a = (uint)round(ReadMap(int2(lo),(int)closePage.x).g*255);
                    uint b = (uint)round(ReadMap(int2(hi),(int)closePage.x).g*255);
                    uint e = (uint)round(ReadMap(int2(lo.x,hi.y),(int)closePage.x).g*255);
                    uint g = (uint)round(ReadMap(int2(hi.x,lo.y),(int)closePage.x).g*255);
                    if ((((a^b)|(a^e)|(a^g)) & 231u) == 0u && a > 0u && a < 64u)
                        c = lerp(c, float3(.11,.205,.157), .60 * ink);
                }
                float rim = saturate(dot(normalize(input.localPosition), normalize(eye-input.localPosition)));
                c *= .78 + .22*smoothstep(.04,.87,rim);
                c = lerp(c,float3(.74,.816,.845),.46*pow(1-rim,7));
                return half4(SRGBToLinear(saturate(c)),1);
            }
            ENDHLSL
        }
    }
}
