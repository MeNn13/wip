using System;
using System.Collections.Generic;
using UnityEngine;

namespace Warfront.Maps
{
    [CreateAssetMenu(menuName = "WARFRONT/Слои карты", fileName = "WorldMapLayers")]
    public sealed class MapLayerProfile : ScriptableObject
    {
        [Serializable] public sealed class Layer
        {
            public string id;
            public string title;
            public Texture2D texture;
            public bool visible;
            [Range(0, 1)] public float opacity = 1;
        }

        [SerializeField] private List<Layer> layers = new List<Layer>();
        public IReadOnlyList<Layer> Layers => layers;
    }
}
