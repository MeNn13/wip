using Warfront.Maps;
using System;
using System.IO;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

[ExecuteAlways, DisallowMultipleComponent, RequireComponent(typeof(MeshFilter))]
public sealed class EarthMapLines : MonoBehaviour, IMapGrid
{
    public TextAsset data;
    public Material lineMaterial;
    public Vector3[] Grid { get; private set; }

    private const int Columns = 1440;
    private const int Rows = Columns / 2;
    private const int TileColumns = 72;
    private const int TileRows = 36;
    private const int TileCount = TileColumns * TileRows;
    private const int BlockSize = 64;
    private const int StyleCount = 17;
    private const uint Magic = 0x324C4657; // WFL2

    private struct Group
    {
        public int tile;
        public int style;
        public uint key;
        public int offset;
        public int length;
    }

    private struct Block
    {
        public uint offset;
        public uint tileAndCount;
    }

    private static readonly int SurfaceId = Shader.PropertyToID("_MapSurface");
    private static readonly int SegmentsId = Shader.PropertyToID("_MapSegments");
    private static readonly int BlocksId = Shader.PropertyToID("_MapBlocks");
    private static readonly int TransformId = Shader.PropertyToID("_MapLocalToWorld");
    private static readonly int CameraId = Shader.PropertyToID("_MapCameraAndAltitude");
    private static readonly int StylesId = Shader.PropertyToID("_MapStyles");

    private readonly Plane[] planes = new Plane[6];
    private readonly Bounds[] tileBounds = new Bounds[TileCount];
    private readonly bool[] visible = new bool[TileCount];
    private readonly Vector4[] styles = new Vector4[StyleCount];

    private MeshFilter meshFilter;
    private Mesh loadedMesh;
    private TextAsset loadedData;
    private GraphicsBuffer surface;
    private GraphicsBuffer segments;
    private GraphicsBuffer blocks;
    private MaterialPropertyBlock properties;
    private Group[] groups;
    private Block[] visibleBlocks;
    private bool reload;

    private void OnEnable()
    {
        meshFilter = GetComponent<MeshFilter>();
        properties = new MaterialPropertyBlock();
        reload = true;
        RenderPipelineManager.beginCameraRendering += Draw;
    }

    private void OnValidate()
    {
        reload = true;
    }

    private void OnDisable()
    {
        RenderPipelineManager.beginCameraRendering -= Draw;
        Release();
    }

    private void Release()
    {
        surface?.Dispose();
        segments?.Dispose();
        blocks?.Dispose();
        Grid = null;
        surface = null;
        segments = null;
        blocks = null;
        properties?.Clear();
        visibleBlocks = null;
        groups = null;
    }

    private void Load(Mesh mesh)
    {
        Release();
        reload = false;
        loadedMesh = mesh;
        loadedData = data;
        if (!mesh || !data)
            return;

        if (mesh.vertexCount != (Columns + 1) * (Rows + 1))
            throw new InvalidDataException("Для линий нужна основная сетка Earth 1440 × 720.");

        NativeArray<uint> words = data.GetData<uint>();
        if (words.Length < 4 || words[0] != Magic || words[3] != Columns ||
            4L + (words[1] + (long)words[2]) * 3 != words.Length || words[2] == 0)
            throw new InvalidDataException("Файл линий карты повреждён или имеет другую версию.");

        int groupCount = (int)words[1];
        int segmentCount = (int)words[2];
        groups = new Group[groupCount];
        int blockCount = 0;
        int offset = 0;
        for (int i = 0; i < groupCount; i++)
        {
            int header = 4 + i * 3;
            uint key = words[header];
            int x = (int)(key & 255);
            int y = (int)((key >> 8) & 255);
            int style = (int)(key >> 16);
            int length = (int)words[header + 2];
            if (x >= TileColumns || y >= TileRows || style >= StyleCount ||
                words[header + 1] != offset || length <= 0 || length > segmentCount - offset)
                throw new InvalidDataException("Некорректный диапазон тайла в файле линий.");

            groups[i] = new Group
            {
                key = key, tile = y * TileColumns + x, style = style, offset = offset, length = length
            };
            blockCount += (length + BlockSize - 1) / BlockSize;
            offset += length;
        }
        if (offset != segmentCount)
            throw new InvalidDataException("Не все линии сопоставлены с тайлами.");

        visibleBlocks = new Block[blockCount];
        blocks = new GraphicsBuffer(GraphicsBuffer.Target.Structured, blockCount, 8);
        segments = new GraphicsBuffer(GraphicsBuffer.Target.Structured, segmentCount * 3, 4);
        segments.SetData(words, 4 + groupCount * 3, 0, segmentCount * 3);
        LoadSurface(mesh);
        properties.SetBuffer(SurfaceId, surface);
        properties.SetBuffer(SegmentsId, segments);
        properties.SetBuffer(BlocksId, blocks);
        BuildTileBounds();
    }

    private void LoadSurface(Mesh mesh)
    {
        // Оптимизатор Unity может переставить вершины. Восстанавливаем порядок по исходным UV.
        using var source = Mesh.AcquireReadOnlyMeshData(mesh);
        using var vertices = new NativeArray<Vector3>(mesh.vertexCount, Allocator.TempJob);
        using var uv = new NativeArray<Vector2>(mesh.vertexCount, Allocator.TempJob);
        using var storage = new NativeArray<Vector3>(mesh.vertexCount, Allocator.TempJob);
        NativeArray<Vector3> ordered = storage;
        source[0].GetVertices(vertices);
        source[0].GetUVs(0, uv);
        for (int i = 0; i < vertices.Length; i++)
        {
            int x = Mathf.RoundToInt(uv[i].x * Columns);
            int y = Mathf.RoundToInt((1f - uv[i].y) * Rows);
            ordered[y * (Columns + 1) + x] = vertices[i];
        }
        surface = new GraphicsBuffer(GraphicsBuffer.Target.Structured, mesh.vertexCount, 12);
        Grid = ordered.ToArray();
        surface.SetData(ordered);
    }

    private void BuildTileBounds()
    {
        // Сфера радиусом 0,069 покрывает диагональ тайла с запасом на сжатие Земли и рельеф.
        for (int i = 0; i < TileCount; i++)
        {
            float lon = ((i % TileColumns + 0.5f) * 5f - 180f) * Mathf.Deg2Rad;
            float lat = (90f - (i / TileColumns + 0.5f) * 5f) * Mathf.Deg2Rad;
            float r = Mathf.Cos(lat);
            Vector3 center = new Vector3(r * Mathf.Sin(lon), Mathf.Sin(lat), -r * Mathf.Cos(lon));
            tileBounds[i] = new Bounds(center, Vector3.one * 0.138f);
        }
    }

    private static float Near(float height, float full, float hidden)
    {
        return Mathf.SmoothStep(1f, 0f, Mathf.InverseLerp(full, hidden, height));
    }

    private void UpdateStyles(float height)
    {
        // x — толщина в пикселях при высоте кадра 1080, y — непрозрачность,
        // z — появление штрихов и акцентного цвета, w — ширина окантовки.
        float close = Near(height, 0.045f, 0.32f);
        float region = Near(height, 0.15f, 1.25f);
        float roads = Near(height, 0.055f, 0.19f);
        float ties = Near(height, 0.04f, 0.1f);
        float network = Near(height, 0.34f, 0.76f);
        float detail = Near(height, 0.048f, 0.18f);
        styles[0] = new Vector4(0.7f + 0.5f * close, 0.79f * Near(height, 0.45f, 2.2f), 0f, 0f);
        styles[1] = new Vector4(0.7f + 0.3f * close, 0.76f * Near(height, 0.18f, 0.85f), 0f, 0f);
        styles[2] = new Vector4(1.1f + 0.46f * close, 0.78f * roads, close, 0.38f);
        styles[3] = new Vector4(1.35f + 0.6f * close, 0.15f * network + 0.75f * Near(height, 0.08f, 0.25f), close, 0.45f * close);
        styles[4] = new Vector4(1.15f, 0.84f * roads, close, 0f);
        styles[5] = new Vector4(1.05f, 0.85f * Near(height, 0.075f, 0.23f), ties, 0f);
        styles[6] = new Vector4(1.25f, 0.2f * network + 0.7f * Near(height, 0.12f, 0.36f), ties, 0f);
        styles[7] = new Vector4(0.65f + 0.3f * close, 0.82f * Near(height, 0.16f, 0.55f), 0f, 0f);
        styles[8] = new Vector4(0.8f + 0.75f * region, 0.9f * Near(height, 0.5f, 1.5f), 0f, 0f);
        styles[9] = new Vector4(0.85f + 1.65f * region, 0.27f + 0.69f * Near(height, 0.55f, 2.4f), 0f, 0f);
        styles[10] = new Vector4(0.8f, 0.55f * Near(height, 0.24f, 0.84f), close, 0f);
        styles[11] = new Vector4(1.06f + 1.03f * region, 0.92f, close, 0.57f + 0.3f * region);
        styles[12] = new Vector4(0.8f, 0.46f * detail, 0f, 0f);
        styles[13] = new Vector4(0.9f, 0.6f * detail, 0f, 0f);
        styles[14] = new Vector4(1.05f, 0.72f * Near(height, 0.06f, 0.25f), 0f, 0f);
        styles[15] = new Vector4(0.85f, 0.64f * detail, 0f, 0f);
        styles[16] = new Vector4(1.1f + 0.46f * close, 0.14f * network + 0.64f * roads, close, 0.38f * close);
    }

    private void Draw(ScriptableRenderContext context, Camera camera)
    {
        if (!lineMaterial || !meshFilter || !camera ||
            (camera.cameraType != CameraType.Game && camera.cameraType != CameraType.SceneView) ||
            (camera.cullingMask & (1 << gameObject.layer)) == 0)
            return;
        Mesh mesh = meshFilter.sharedMesh;
        if (reload || data != loadedData || mesh != loadedMesh)
        {
            try
            {
                Load(mesh);
            }
            catch (Exception exception)
            {
                Release();
                Debug.LogException(exception, this);
            }
        }
        if (surface == null)
            return;

        Vector3 eye = transform.InverseTransformPoint(camera.transform.position);
        float distance = eye.magnitude;
        if (distance < 0.99f)
            return;
        float altitude = Mathf.Max(0.001f, distance - 1f);
        UpdateStyles(altitude);
        Matrix4x4 localToWorld = transform.localToWorldMatrix;
        GeometryUtility.CalculateFrustumPlanes(camera.projectionMatrix * camera.worldToCameraMatrix * localToWorld, planes);
        Vector3 direction = eye / distance;
        float horizon = camera.orthographic ? -0.07f : 0.992f / distance - 0.07f;
        for (int i = 0; i < TileCount; i++)
        {
            Bounds bounds = tileBounds[i];
            visible[i] = Vector3.Dot(direction, bounds.center) > horizon &&
                GeometryUtility.TestPlanesAABB(planes, bounds);
        }

        // Для каждого кадра меняется только список видимых блоков. Координаты остаются на GPU.
        int count = 0;
        foreach (Group group in groups)
        {
            if (!visible[group.tile] || styles[group.style].y < 0.003f)
                continue;
            for (int i = 0; i < group.length; i += BlockSize)
            {
                int size = Mathf.Min(BlockSize, group.length - i);
                visibleBlocks[count++] = new Block
                {
                    offset = (uint)(group.offset + i),
                    tileAndCount = group.key | ((uint)size << 24)
                };
            }
        }
        if (count == 0)
            return;
        blocks.SetData(visibleBlocks, 0, 0, count);
        properties.SetMatrix(TransformId, localToWorld);
        properties.SetVector(CameraId, new Vector4(eye.x, eye.y, eye.z, altitude));
        properties.SetVectorArray(StylesId, styles);
        Vector3 scale = transform.lossyScale;
        float diameter = 2.04f * Mathf.Max(Mathf.Abs(scale.x), Mathf.Max(Mathf.Abs(scale.y), Mathf.Abs(scale.z)));
        var draw = new RenderParams(lineMaterial)
        {
            camera = camera,
            layer = gameObject.layer,
            worldBounds = new Bounds(transform.position, Vector3.one * diameter),
            matProps = properties,
            shadowCastingMode = ShadowCastingMode.Off,
            receiveShadows = false,
            lightProbeUsage = LightProbeUsage.Off
        };
        Graphics.RenderPrimitives(draw, MeshTopology.Triangles, count * BlockSize * 6);
    }
}
