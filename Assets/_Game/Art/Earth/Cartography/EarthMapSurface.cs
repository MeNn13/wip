using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.InputSystem;


[DisallowMultipleComponent]
[DefaultExecutionOrder(100)]
public sealed class EarthMapSurface : MonoBehaviour
{
    private const int PageSize = 720;
    private const int Border = 2;
    private const int TileSize = PageSize + 2 * Border;
    private const int DataSize = TileSize * TileSize * 4;
    private const int CoarseCount = 30 * 15;
    private const int PageCount = CoarseCount + 120 * 60;
    private const int CacheSize = 64;
    private const int LookupWidth = 120;

    public Camera mapCamera;
    [Range(0, 3)] public int mapMode;

    private readonly long[] offsets = new long[PageCount];
    private readonly int[] sizes = new int[PageCount];
    private readonly int[] locations = new int[PageCount];
    private readonly int[] residents = new int[CacheSize];
    private readonly int[] priorities = new int[PageCount];
    private readonly Color32[] lookup = new Color32[LookupWidth * 75];
    private readonly List<(float distance, int page)> requested = new();
    private readonly Queue<int> queue = new();
    private readonly List<ReadJob> reads = new();
    private readonly Stack<byte[]> buffers = new();
    private MaterialPropertyBlock properties;
    private Renderer[] surfaces;
    private Texture2DArray tiles;
    private Texture2D directory;
    private Texture2D upload;
    private const int PartSize = 64 * 1024 * 1024;
    private readonly List<string> parts = new();
    private Vector3 previousDirection;
    private float previousAltitude = -1;
    private float previousAspect;
    private bool ready;
    private bool dirty;
    private bool showSymbols = true;

    private sealed class ReadJob
    {
        public int page;
        public byte[] data;
        public Task task;
    }

    private void OnEnable()
    {
        surfaces = GetComponentsInChildren<MeshRenderer>(true);
        properties = new MaterialPropertyBlock();
        parts.Clear();
        string archive = Path.Combine(Application.streamingAssetsPath, "Warfront", "EarthMap.wft");
        Array.Fill(locations, -1);
        Array.Fill(residents, -1);
        previousAltitude = -1;
        try
        {
            using var stream = File.OpenRead(archive);
            using var reader = new BinaryReader(stream);
            if (reader.ReadUInt32() != 0x314d4657 || reader.ReadInt32() != PageSize ||
                reader.ReadInt32() != Border || reader.ReadInt32() != PageCount)
                throw new InvalidDataException("Версия атласа не соответствует карте.");
            parts.Add(archive);
            long partLength = stream.Length;
            for (int i = 0; i < PageCount; i++)
            {
                offsets[i] = reader.ReadInt64();
                sizes[i] = reader.ReadInt32();
                int part = (int)(offsets[i] / PartSize);
                if (part == parts.Count)
                {
                    string path = Path.Combine(Path.GetDirectoryName(archive), $"EarthMap.{part:00}.wft");
                    partLength = new FileInfo(path).Length;
                    parts.Add(path);
                }
                if (part != parts.Count - 1 || offsets[i] < 16 + PageCount * 12 ||
                    sizes[i] <= 0 || offsets[i] % PartSize + sizes[i] > partLength)
                    throw new InvalidDataException("Повреждён индекс тайлов поверхности.");
            }

            tiles = new Texture2DArray(TileSize, TileSize, CacheSize, TextureFormat.RGBA32, false, true)
                { name = "Кэш карты", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp };
            tiles.Apply(false, true);
            directory = new Texture2D(LookupWidth, 75, TextureFormat.RGBA32, false, true)
                { name = "Адреса тайлов", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp };
            upload = new Texture2D(TileSize, TileSize, TextureFormat.RGBA32, false, true);
            Array.Clear(lookup, 0, lookup.Length);
            dirty = true;
            ready = true;
            properties.SetTexture("_Tiles", tiles);
            properties.SetTexture("_Directory", directory);
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is InvalidDataException)
        {
            Debug.LogError($"Детализация поверхности недоступна. {e.Message}", this);
        }
        ApplySurface();
    }

    private void OnDisable()
    {
        ready = false;
        reads.Clear();
        queue.Clear();
        buffers.Clear();
        if (surfaces != null)
            foreach (var surface in surfaces)
                if (surface) surface.SetPropertyBlock(null);
        if (upload) Destroy(upload);
        if (tiles) Destroy(tiles);
        if (directory) Destroy(directory);
    }

    private void LateUpdate()
    {
        var keys = Keyboard.current;
        if (keys != null)
        {
            if (keys.digit1Key.wasPressedThisFrame) mapMode = 0;
            if (keys.digit2Key.wasPressedThisFrame) mapMode = 1;
            if (keys.digit3Key.wasPressedThisFrame) mapMode = 2;
            if (keys.digit4Key.wasPressedThisFrame) mapMode = 3;
            if (keys.tKey.wasPressedThisFrame) showSymbols = !showSymbols;
        }
        ApplySurface();
    }

    public void ApplySurface()
    {
        if (!mapCamera || properties == null) return;
        Vector3 eye = transform.InverseTransformPoint(mapCamera.transform.position);
        float altitude = Mathf.Max(0.001f, eye.magnitude - 1f);
        if (ready)
        {
            Vector3 direction = eye.normalized;
            float threshold = Mathf.Clamp(altitude * .018f, .001f, .03f);
            if ((direction - previousDirection).sqrMagnitude > threshold * threshold ||
                Mathf.Abs(previousAltitude - altitude) > threshold ||
                Mathf.Abs(mapCamera.aspect - previousAspect) > .005f)
            {
                SelectPages(direction, altitude);
                previousDirection = direction;
                previousAltitude = altitude;
                previousAspect = mapCamera.aspect;
            }
            ProcessReads();
            UpdateDirectory();
        }
        properties.SetFloat("_Streaming", ready ? 1f : 0f);
        properties.SetFloat("_MapMode", mapMode);
        properties.SetFloat("_ShowSymbols", showSymbols ? 1f : 0f);
        foreach (var surface in surfaces)
            if (surface) surface.SetPropertyBlock(properties);
    }

    private void SelectPages(Vector3 direction, float altitude)
    {
        requested.Clear();
        queue.Clear();
        Array.Fill(priorities, int.MaxValue);
        // Обратный переход от геоцентрической широты к широте WGS84.
        float latitude = Mathf.Atan2(direction.y, .99330562f * new Vector2(direction.x, direction.z).magnitude) * Mathf.Rad2Deg;
        float longitude = Mathf.Atan2(direction.x, -direction.z) * Mathf.Rad2Deg;
        float halfHeight = Mathf.Tan(mapCamera.fieldOfView * Mathf.Deg2Rad * .5f) * altitude * Mathf.Rad2Deg;
        if (altitude < .96f)
            AddRange(0, 12, latitude, longitude, halfHeight, altitude < .18f ? .3f : 0f);
        if (altitude < .26f)
            AddRange(CoarseCount, 3, latitude, longitude, halfHeight, altitude < .18f ? 0f : .45f);
        requested.Sort((a, b) => a.distance.CompareTo(b.distance));
        for (int i = 0; i < Mathf.Min(requested.Count, CacheSize); i++)
        {
            int id = requested[i].page;
            priorities[id] = i;
            if (locations[id] == -1) queue.Enqueue(id);
        }
    }

    private void AddRange(int offset, int degrees, float lat, float lon, float halfHeight, float bias)
    {
        int columns = 360 / degrees;
        int rows = 180 / degrees;
        float height = halfHeight * 1.28f + degrees;
        float width = halfHeight * mapCamera.aspect * 1.28f + degrees;
        int first = Mathf.Max(0, Mathf.FloorToInt((90f - lat - height) / degrees));
        int last = Mathf.Min(rows - 1, Mathf.FloorToInt((90f - lat + height) / degrees));
        for (int row = first; row <= last; row++)
        {
            float y = 90f - (row + .5f) * degrees;
            float cos = Mathf.Max(.005f, Mathf.Cos(y * Mathf.Deg2Rad));
            float dy = (y - lat) / height;
            for (int col = 0; col < columns; col++)
            {
                float dx = Mathf.DeltaAngle(lon, (col + .5f) * degrees - 180f) * cos / width;
                if (Mathf.Abs(dx) <= 1f)
                    requested.Add((dx * dx + dy * dy + bias, offset + row * columns + col));
            }
        }
    }

    // Декомпрессия идёт в фоне. На GPU копируется только обновлённый срез массива.
    private void ProcessReads()
    {
        for (int i = reads.Count - 1; i >= 0; i--)
        {
            ReadJob job = reads[i];
            if (!job.task.IsCompleted) continue;
            reads.RemoveAt(i);
            locations[job.page] = -1;
            if (job.task.IsFaulted)
            {
                Debug.LogError($"Не удалось прочитать карту. {job.task.Exception.GetBaseException().Message}", this);
                ready = false;
                return;
            }
            if (priorities[job.page] < CacheSize)
                Install(job);
            buffers.Push(job.data);
        }
        while (reads.Count < 3 && queue.Count > 0)
        {
            int id = queue.Dequeue();
            if (locations[id] != -1) continue;
            var job = new ReadJob { page = id, data = buffers.Count > 0 ? buffers.Pop() : new byte[DataSize] };
            locations[id] = -2;
            string file = parts[(int)(offsets[id] / PartSize)];
            long position = offsets[id] % PartSize;
            int length = sizes[id];
            job.task = Task.Run(() => Unpack(file, position, length, job.data));
            reads.Add(job);
        }
    }

    private static void Unpack(string file, long position, int length, byte[] result)
    {
        using var stream = File.OpenRead(file);
        stream.Position = position;
        using var inflater = new DeflateStream(stream, CompressionMode.Decompress);
        int n = 0;
        while (n < result.Length)
        {
            int read = inflater.Read(result, n, result.Length - n);
            if (read == 0) throw new InvalidDataException($"Неполный тайл {position}, {length} байт.");
            n += read;
        }
    }

    private static int Address(int id)
    {
        return id < CoarseCount ? id % 30 + id / 30 * LookupWidth : 15 * LookupWidth + id - CoarseCount;
    }

    private void Install(ReadJob job)
    {
        int slot = 0;
        for (int i = 0; i < CacheSize; i++)
        {
            if (residents[i] < 0) { slot = i; break; }
            if (priorities[residents[i]] > priorities[residents[slot]]) slot = i;
        }
        int old = residents[slot];
        if (old >= 0)
        {
            lookup[Address(old)] = default;
            locations[old] = -1;
        }
        upload.LoadRawTextureData(job.data);
        upload.Apply(false, false);
        Graphics.CopyTexture(upload, 0, 0, tiles, slot, 0);
        residents[slot] = job.page;
        locations[job.page] = slot;
        lookup[Address(job.page)] = new Color32((byte)(slot + 1), 0, 0, 255);
        dirty = true;
    }

    private void UpdateDirectory()
    {
        int advance = Mathf.Max(1, Mathf.RoundToInt(Time.unscaledDeltaTime * 1550f));
        foreach (int id in residents)
        {
            if (id < 0) continue;
            int k = Address(id);
            if (lookup[k].g == 255) continue;
            lookup[k].g = (byte)Mathf.Min(255, lookup[k].g + advance);
            dirty = true;
        }
        if (!dirty) return;
        directory.SetPixels32(lookup);
        directory.Apply(false, false);
        dirty = false;
    }
}
