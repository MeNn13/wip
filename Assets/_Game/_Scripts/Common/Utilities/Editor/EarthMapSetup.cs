using System;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Warfront.Maps;

public static class EarthMapSetup
{
    private const string Earth = "Assets/_Game/Art/Earth/";
    private const string Folder = Earth + "Cartography/";
    private const string Levels = "Assets/_Game/Levels/Scenes/";

    [MenuItem("Warfront/Карта/Подключить экспорт QGIS к глобусу")]
    public static void Install()
    {
        if (EditorApplication.isPlayingOrWillChangePlaymode)
            throw new InvalidOperationException("Сначала выйдите из режима игры.");
        if (!Application.isBatchMode)
        {
            for (int i = 0; i < SceneManager.sceneCount; i++)
                if (SceneManager.GetSceneAt(i).isDirty)
                {
                    EditorUtility.DisplayDialog("Карта мира", "Сохраните изменения в открытых сценах перед настройкой глобуса.", "Закрыть");
                    return;
                }
        }
        SceneSetup[] setup = EditorSceneManager.GetSceneManagerSetup();
        try
        {
            var overview = Mask("MapOverview.png", 7200, 3600);
            var palette = Mask("MapPalette.png", 256, 1);
            var importer = AssetImporter.GetAtPath(Earth + "Earth.earthgrid");
            var settings = new SerializedObject(importer);
            settings.FindProperty("reliefExaggeration").floatValue = 1f;
            settings.FindProperty("longitudeSegments").intValue = 1440;
            settings.FindProperty("includeOceanFloor").boolValue = false;
            if (settings.ApplyModifiedPropertiesWithoutUndo()) importer.SaveAndReimport();

            Material ground = MapMaterial("EarthCartography");
            ground.SetTexture("_Overview", overview);
            ground.SetTexture("_Palette", palette);
            Material ink = MapMaterial("EarthMapLines");
            EditorUtility.SetDirty(ground);
            AssetDatabase.SaveAssets();
            var lines = Load<TextAsset>("EarthMapLines.bytes");
            var gazetteer = Load<TextAsset>("EarthGazetteer.bytes");
            foreach (string name in new[] { "Earth", "SampleScene" })
            {
                var scene = EditorSceneManager.OpenScene(Levels + name + ".unity");
                var orbit = UnityEngine.Object.FindAnyObjectByType<EarthOrbitCamera>();
                if (!orbit) throw new InvalidOperationException("Не найдена камера глобуса в " + name);
                var cameraSettings = new SerializedObject(orbit);
                var collider = (MeshCollider)cameraSettings.FindProperty("globe").objectReferenceValue;
                var globe = collider.gameObject;
                var camera = orbit.GetComponent<Camera>();
                Component<MapLifetimeScope>(camera.gameObject);
                if (globe.GetComponent<MeshFilter>().sharedMesh.vertexCount != 1441 * 721)
                    throw new InvalidOperationException("Неверная сетка глобуса в " + name);
                cameraSettings.FindProperty("minimumAltitudeInRadii").floatValue = .031f;
                cameraSettings.ApplyModifiedPropertiesWithoutUndo();
                camera.clearFlags = CameraClearFlags.SolidColor;
                camera.backgroundColor = new Color(.027f, .046f, .062f);
                foreach (var renderer in globe.GetComponentsInChildren<MeshRenderer>(true))
                    renderer.sharedMaterial = ground;
                var surface = Component<EarthMapSurface>(globe);
                surface.mapCamera = camera;
                var symbols = Component<EarthMapLines>(globe);
                symbols.data = lines;
                symbols.lineMaterial = ink;
                var labels = Component<EarthMapLabels>(camera.gameObject);
                labels.gazetteer = gazetteer;
                labels.globe = globe.transform;
                var inspector = Component<EarthMapInspector>(camera.gameObject);
                inspector.globe = collider;
                EditorSceneManager.MarkSceneDirty(scene);
                if (!EditorSceneManager.SaveScene(scene))
                    throw new InvalidOperationException("Ошибка сохранения " + name);
                Debug.Log($"WARFRONT {name} — слои подключены.");
            }
        }
        finally
        {
            if (!Application.isBatchMode && setup.Length != 0)
                EditorSceneManager.RestoreSceneManagerSetup(setup);
        }
    }

    private static T Component<T>(GameObject obj) where T : Component =>
        obj.TryGetComponent<T>(out var existing) ? existing : obj.AddComponent<T>();

    private static T Load<T>(string file) where T : UnityEngine.Object =>
        AssetDatabase.LoadAssetAtPath<T>(Folder + file) ??
            throw new InvalidOperationException("Отсутствует " + file);

    private static Material MapMaterial(string name)
    {
        var shader = Load<Shader>(name + ".shader");
        if (ShaderUtil.ShaderHasError(shader)) throw new InvalidOperationException("Ошибка шейдера " + name);
        string file = Folder + name + ".mat";
        var mat = AssetDatabase.LoadAssetAtPath<Material>(file);
        if (!mat)
        {
            mat = new Material(shader);
            AssetDatabase.CreateAsset(mat, file);
        }
        else mat.shader = shader;
        return mat;
    }

    // В каналах записаны целочисленные индексы. Сжатие и коррекция гаммы изменили бы классы.
    private static Texture2D Mask(string file, int width, int height)
    {
        var t = (TextureImporter)AssetImporter.GetAtPath(Folder + file);
        t.textureType = TextureImporterType.Default;
        t.sRGBTexture = false;
        t.npotScale = TextureImporterNPOTScale.None;
        t.mipmapEnabled = false;
        t.isReadable = false;
        t.filterMode = FilterMode.Point;
        t.wrapMode = TextureWrapMode.Clamp;
        t.alphaSource = TextureImporterAlphaSource.FromInput;
        t.alphaIsTransparency = false;
        t.maxTextureSize = 8192;
        t.textureCompression = TextureImporterCompression.Uncompressed;
        t.SaveAndReimport();
        var texture = Load<Texture2D>(file);
        if (texture.width != width || texture.height != height || texture.format != TextureFormat.RGBA32)
            throw new InvalidOperationException($"Формат {file} — {texture.width}×{texture.height}, {texture.format}.");
        return texture;
    }
}
