using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace Warfront.Maps.Editor
{
    public sealed class GlobeLayersWindow : EditorWindow
    {
        private const string Earth = "Assets/_Game/Levels/Scenes/Earth.unity";
        private const string LocalEarth = "Assets/_Game/Levels/Scenes/Earth.Qgis.local.unity";
        private const string LocalData = "Assets/_Game/Art/Earth/LocalQgis";
        private const string LocalProfile = LocalData + "/WorldMapLayers.asset";
        [Serializable] private sealed class Manifest
        {
            public int version, width, height;
            public string crs;
            public Entry[] layers;
        }
        [Serializable] private sealed class Entry { public string id, name, file; }

        [SerializeField] private MapLayerProfile profile;
        [SerializeField] private TextAsset manifest;
        [SerializeField] private MeshRenderer globe;
        private Vector2 scroll;
        private string error;

        [MenuItem("WARFRONT/Слои глобуса")]
        private static void Open() => GetWindow<GlobeLayersWindow>("Слои глобуса");

        private void OnGUI()
        {
            profile = (MapLayerProfile)EditorGUILayout.ObjectField("Набор слоёв", profile, typeof(MapLayerProfile), false);
            manifest = (TextAsset)EditorGUILayout.ObjectField("Манифест QGIS", manifest, typeof(TextAsset), false);
            globe = (MeshRenderer)EditorGUILayout.ObjectField("Глобус", globe, typeof(MeshRenderer), true);
            using (new EditorGUI.DisabledScope(!manifest || !profile))
                if (GUILayout.Button("Импортировать слои")) Run(() => Import(profile, manifest));
            using (new EditorGUI.DisabledScope(!profile || !globe))
                if (GUILayout.Button("Назначить набор глобусу")) Run(() => Apply(globe, profile, true));
            if (!string.IsNullOrEmpty(error)) EditorGUILayout.HelpBox(error, MessageType.Error);
            if (!profile)
            {
                EditorGUILayout.HelpBox("Набор создаётся через Assets → Create → WARFRONT → Слои карты.", MessageType.Info);
                return;
            }

            scroll = EditorGUILayout.BeginScrollView(scroll);
            var serialized = new SerializedObject(profile);
            var layers = serialized.FindProperty("layers");
            EditorGUILayout.PropertyField(layers, new GUIContent("Порядок от нижнего слоя к верхнему"), true);
            if (serialized.ApplyModifiedProperties())
            {
                AssetDatabase.SaveAssetIfDirty(profile);
                if (globe && globe.TryGetComponent(out GlobeMapLayers renderer))
                {
                    renderer.Refresh();
                    SceneView.RepaintAll();
                }
            }
            EditorGUILayout.EndScrollView();
        }

        private void Run(Action operation)
        {
            error = null;
            try { operation(); }
            catch (Exception ex) { error = ex.Message; }
        }

        private static void Import(MapLayerProfile asset, TextAsset json)
        {
            string file = AssetDatabase.GetAssetPath(json);
            if (!file.StartsWith("Assets/", StringComparison.Ordinal))
                throw new InvalidDataException("Положи манифест и PNG в одну папку внутри Assets.");
            Manifest manifest = JsonUtility.FromJson<Manifest>(json.text);
            if (manifest == null || manifest.version != 1 || manifest.crs != "EPSG:4326" ||
                manifest.width is not (1024 or 2048 or 4096 or 8192) ||
                manifest.height != manifest.width / 2 || manifest.layers == null || manifest.layers.Length == 0)
                throw new InvalidDataException("Ожидается непустой манифест QGIS v1, EPSG:4326, соотношение 2:1.");

            string dir = file.Substring(0, file.LastIndexOf('/') + 1);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var texturePaths = new List<string>();
            foreach (var layer in manifest.layers)
            {
                if (layer == null || layer.id == null || !Regex.IsMatch(layer.id, @"\A[a-z][a-z0-9_-]*\z") ||
                    !ids.Add(layer.id) || layer.file != layer.id + ".png")
                    throw new InvalidDataException("Ключи слоёв должны быть уникальны; PNG называется по ключу.");
                string path = dir + layer.file;
                if (AssetImporter.GetAtPath(path) is not TextureImporter importer)
                    throw new InvalidDataException($"Файл {layer.file} отсутствует или не импортирован как текстура.");
                importer.GetSourceTextureWidthAndHeight(out int w, out int h);
                if (w != manifest.width || h != manifest.height)
                    throw new InvalidDataException($"Размер {layer.file} не совпадает с манифестом.");
                texturePaths.Add(path);
            }

            var target = new SerializedObject(asset);
            var layers = target.FindProperty("layers");
            var existing = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < layers.arraySize; i++)
            {
                string key = layers.GetArrayElementAtIndex(i).FindPropertyRelative("id").stringValue;
                if (!string.IsNullOrEmpty(key) && !existing.TryAdd(key, i))
                    throw new InvalidDataException($"Набор уже содержит повтор ключа {key}.");
            }

            for (int i = 0; i < manifest.layers.Length; i++)
            {
                var importer = (TextureImporter)AssetImporter.GetAtPath(texturePaths[i]);
                if (importer.maxTextureSize != manifest.width || importer.wrapModeU != TextureWrapMode.Repeat ||
                    importer.wrapModeV != TextureWrapMode.Clamp || !importer.mipmapEnabled ||
                    !importer.sRGBTexture || !importer.alphaIsTransparency ||
                    importer.textureCompression != TextureImporterCompression.CompressedHQ)
                {
                    importer.maxTextureSize = manifest.width;
                    importer.wrapModeU = TextureWrapMode.Repeat;
                    importer.wrapModeV = TextureWrapMode.Clamp;
                    importer.sRGBTexture = true;
                    importer.mipmapEnabled = true;
                    importer.alphaIsTransparency = true;
                    importer.textureCompression = TextureImporterCompression.CompressedHQ;
                    importer.SaveAndReimport();
                }
                var entry = manifest.layers[i];
                bool isNew = !existing.TryGetValue(entry.id, out int index);
                if (isNew) { index = layers.arraySize; layers.arraySize++; }
                var item = layers.GetArrayElementAtIndex(index);
                item.FindPropertyRelative("id").stringValue = entry.id;
                item.FindPropertyRelative("title").stringValue = entry.name;
                item.FindPropertyRelative("texture").objectReferenceValue = AssetDatabase.LoadAssetAtPath<Texture2D>(texturePaths[i]);
                if (isNew)
                {
                    item.FindPropertyRelative("visible").boolValue = entry.id is "vegetation" or "ice" or "oceans" or "coast" or "rivers";
                    item.FindPropertyRelative("opacity").floatValue = 1f;
                }
            }
            target.ApplyModifiedProperties();
            AssetDatabase.SaveAssetIfDirty(asset);
        }

        private static void Apply(MeshRenderer mesh, MapLayerProfile value, bool recordUndo)
        {
            if (!mesh || !mesh.sharedMaterial || !mesh.sharedMaterial.HasProperty("_MapOverlay"))
                throw new InvalidDataException("Выбери MeshRenderer глобуса с материалом WARFRONT/Land Cover 1960.");
            if (!mesh.TryGetComponent(out GlobeMapLayers component))
                component = recordUndo ? Undo.AddComponent<GlobeMapLayers>(mesh.gameObject) : mesh.gameObject.AddComponent<GlobeMapLayers>();
            if (recordUndo) Undo.RecordObject(component, "Назначить слои глобусу");
            component.SetProfile(value);
            EditorUtility.SetDirty(component);
            EditorSceneManager.MarkSceneDirty(mesh.gameObject.scene);
            SceneView.RepaintAll();
        }

        // Для отдельной копии проекта: штатная сцена без локальных ссылок,
        // проверочная сцена с реальными экспортами.
        public static void ConfigureAndVerifyLocal()
        {
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
            var manifest = AssetDatabase.LoadAssetAtPath<TextAsset>(LocalData + "/map-layers.json");
            if (!manifest) throw new InvalidDataException("Локальный манифест QGIS не найден.");
            var profile = AssetDatabase.LoadAssetAtPath<MapLayerProfile>(LocalProfile);
            if (!profile)
            {
                profile = CreateInstance<MapLayerProfile>();
                AssetDatabase.CreateAsset(profile, LocalProfile);
            }
            Import(profile, manifest);
            var scene = EditorSceneManager.OpenScene(Earth, OpenSceneMode.Single);
            MeshRenderer renderer = null;
            foreach (GameObject root in scene.GetRootGameObjects())
                foreach (var candidate in root.GetComponentsInChildren<MeshRenderer>(true))
                    if (candidate.sharedMaterial && candidate.sharedMaterial.HasProperty("_MapOverlay"))
                        renderer = candidate;
            if (!renderer) throw new InvalidDataException("В Earth.unity не найден материал карты.");
            Apply(renderer, null, false);
            if (!EditorSceneManager.SaveScene(scene, Earth)) throw new IOException("Сохранение Earth не удалось.");
            Apply(renderer, profile, false);
            if (!EditorSceneManager.SaveScene(scene, LocalEarth, true)) throw new IOException("Сохранение локального глобуса не удалось.");
            AssetDatabase.SaveAssets();

            var shader = renderer.sharedMaterial.shader;
            var composite = Resources.Load<Shader>("GlobeOverlayComposite");
            if (!composite || ShaderUtil.ShaderHasError(composite) || ShaderUtil.ShaderHasError(shader))
                throw new InvalidDataException("Ошибка компиляции шейдера карты.");
            var mesh = renderer.GetComponent<MeshFilter>().sharedMesh;
            if (!mesh || mesh.uv.Length < 100) throw new InvalidDataException("У глобуса нет UV.");
            var uv = mesh.uv;
            if (uv[0] != Vector2.up || uv[uv.Length - 1] != Vector2.right)
                throw new InvalidDataException("Развёртка не совпадает с мировым снимком QGIS.");
            foreach (var layer in profile.Layers)
                if (!layer.texture || layer.texture.width != layer.texture.height * 2)
                    throw new InvalidDataException($"Нерабочая текстура слоя {layer.id}.");

            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Null)
            {
                renderer.GetComponent<GlobeMapLayers>().Refresh();
                var block = new MaterialPropertyBlock();
                renderer.GetPropertyBlock(block);
                if (block.GetFloat("_MapOverlayEnabled") != 1f ||
                    block.GetTexture("_MapOverlay") is not RenderTexture atlas || !atlas.IsCreated())
                    throw new InvalidDataException("GPU не получил композицию слоёв.");
                var previous = RenderTexture.active;
                var pixel = new Texture2D(1, 1, TextureFormat.RGBA32, false, true);
                try
                {
                    RenderTexture.active = atlas;
                    // Центр контрольного пикселя по координатам в районе Парижа.
                    pixel.ReadPixels(new Rect(Mathf.Floor((2.35f + 180f) / 360f * atlas.width),
                                               Mathf.Floor((48.86f + 90f) / 180f * atlas.height), 1, 1), 0, 0);
                    if (pixel.GetPixel(0, 0).a <= 0.01f)
                        throw new InvalidDataException("Композиция не покрывает контрольную точку у Парижа.");
                }
                finally
                {
                    RenderTexture.active = previous;
                    DestroyImmediate(pixel);
                }
                Debug.Log("WARFRONT_QGIS_GPU_OVERLAY_OK");
            }
            Debug.Log($"WARFRONT_QGIS_SCENE_OK layers={profile.Layers.Count}");
        }
    }
}
