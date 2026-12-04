using UnityEngine;

namespace Warfront.Maps
{
    [ExecuteAlways, DisallowMultipleComponent, RequireComponent(typeof(MeshRenderer))]
    public sealed class GlobeMapLayers : MonoBehaviour
    {
        [SerializeField] private MapLayerProfile profile;
        [SerializeField, Range(1024, 8192)] private int width = 4096;
        private static readonly int Overlay = Shader.PropertyToID("_MapOverlay");
        private static readonly int LayerTexture = Shader.PropertyToID("_LayerTexture");
        private static readonly int LayerOpacity = Shader.PropertyToID("_LayerOpacity");
        private Material composite;
        private RenderTexture result;
        private MaterialPropertyBlock block;
        private MeshRenderer target;
        private int lastStamp;
        private bool dirty = true;

        public MapLayerProfile Profile => profile;
        public void SetProfile(MapLayerProfile value) { profile = value; dirty = true; }
        private void OnValidate() { dirty = true; }
        private void OnEnable() { target = GetComponent<MeshRenderer>(); dirty = true; }

        private void Update() => Refresh();

        public void Refresh()
        {
            if (!isActiveAndEnabled || !target) return;
            int size = Mathf.Clamp(Mathf.ClosestPowerOfTwo(width), 1024, Mathf.Min(8192, SystemInfo.maxTextureSize));
            int stamp = size;
            bool any = false;
            unchecked
            {
                if (profile)
                    foreach (var layer in profile.Layers)
                    {
                        if (layer == null || !layer.visible || !layer.texture || layer.opacity <= 0) continue;
                        stamp = (stamp * 397) ^ layer.texture.GetEntityId().GetHashCode();
                        stamp = (stamp * 397) ^ layer.texture.updateCount.GetHashCode();
                        stamp = (stamp * 397) ^ layer.opacity.GetHashCode();
                        any = true;
                    }
            }

            if (!dirty && lastStamp == stamp) return;
            dirty = false;
            lastStamp = stamp;
            if (!any) { Bind(Texture2D.blackTexture, false); ReleaseResult(); return; }

            if (!composite)
            {
                var shader = Resources.Load<Shader>("GlobeOverlayComposite");
                if (!shader || !shader.isSupported) return;
                composite = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            }
            if (!result || result.width != size)
            {
                ReleaseResult();
                result = new RenderTexture(size, size / 2, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear)
                {
                    name = "WARFRONT QGIS layers",
                    hideFlags = HideFlags.HideAndDontSave,
                    useMipMap = true,
                    autoGenerateMips = false,
                    filterMode = FilterMode.Trilinear,
                    wrapModeU = TextureWrapMode.Repeat,
                    wrapModeV = TextureWrapMode.Clamp,
                };
                result.Create();
            }
            var scratch = RenderTexture.GetTemporary(size, size / 2, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            var active = RenderTexture.active;
            try
            {
                RenderTexture.active = result;
                GL.Clear(false, true, Color.clear);
                foreach (var layer in profile.Layers)
                {
                    if (layer == null || !layer.visible || !layer.texture || layer.opacity <= 0) continue;
                    composite.SetTexture(LayerTexture, layer.texture);
                    composite.SetFloat(LayerOpacity, Mathf.Clamp01(layer.opacity));
                    Graphics.Blit(result, scratch, composite);
                    Graphics.Blit(scratch, result);
                }
                result.GenerateMips();
            }
            finally
            {
                RenderTexture.active = active;
                RenderTexture.ReleaseTemporary(scratch);
            }
            Bind(result, true);
        }

        private void Bind(Texture value, bool enabled)
        {
            if (!target) return;
            block ??= new MaterialPropertyBlock();
            target.GetPropertyBlock(block);
            block.SetTexture(Overlay, value);
            block.SetFloat("_MapOverlayEnabled", enabled ? 1f : 0f);
            target.SetPropertyBlock(block);
        }

        private void OnDisable()
        {
            Bind(Texture2D.blackTexture, false);
            ReleaseResult();
            if (composite)
            {
                if (Application.isPlaying) Destroy(composite); else DestroyImmediate(composite);
                composite = null;
            }
        }

        private void ReleaseResult()
        {
            if (!result) return;
            result.Release();
            if (Application.isPlaying) Destroy(result); else DestroyImmediate(result);
            result = null;
        }
    }
}
