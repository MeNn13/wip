Shader "Hidden/WARFRONT/GlobeOverlayComposite"
{
    Properties
    {
        _MainTex ("Previous", 2D) = "black" {}
        _LayerTexture ("Layer", 2D) = "black" {}
        _LayerOpacity ("Opacity", Range(0, 1)) = 1
    }
    SubShader
    {
        Cull Off ZWrite Off ZTest Always
        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #include "UnityCG.cginc"
            sampler2D _MainTex;
            sampler2D _LayerTexture;
            float _LayerOpacity;
            half4 frag(v2f_img input) : SV_Target
            {
                half4 prev = tex2D(_MainTex, input.uv);
                half4 layer = tex2D(_LayerTexture, input.uv);
                layer.a *= _LayerOpacity;
                // В накопительной текстуре RGB уже умножен на альфа.
                return half4(layer.rgb * layer.a, layer.a) + prev * (1 - layer.a);
            }
            ENDCG
        }
    }
}
