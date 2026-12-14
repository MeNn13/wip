using Warfront.Maps;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.UI;

[DisallowMultipleComponent]
[DefaultExecutionOrder(500)]
[RequireComponent(typeof(Camera))]
public sealed class EarthMapLabels : MonoBehaviour, IMapLabels
{
    public bool Visible { get => enabled; set => enabled = value; }
    public Transform globe;
    public TextAsset gazetteer;

    private const int Country = 0;
    private const int Village = 1;
    private const int Town = 2;

    private Camera view;
    private Canvas canvas;
    private Layer markers;
    private Typeface countries;
    private Typeface places;
    private Label[] labels;
    private TextAsset loaded;
    private readonly List<Rect> occupied = new List<Rect>(128);
    private readonly HashSet<string> printed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private readonly List<Label> visible = new List<Label>(128);
    private PlanetDisc disc;
    private Matrix4x4 lastProjection;
    private Vector2 lastSize;
    private bool fontChanged;
    private bool animating;

    private sealed class Label
    {
        public byte kind;
        public string title;
        public Vector3 point;
        public Vector3 normal;
        public Vector3 axis;
        public float importance;
        public float span;
        public float maximumAltitude;
        public float width;
        public float baseline;
        public Vector2 position;
        public Vector2 marker;
        public Vector2 direction;
        public float fontSize;
        public float spacing;
        public float radius;
        public float opacity;
        public float targetOpacity;
        public int side;
        public bool wasVisible;
    }

    private void OnEnable()
    {
        view = GetComponent<Camera>();
        Font.textureRebuilt += OnFontChanged;
    }

    private void OnDisable()
    {
        Font.textureRebuilt -= OnFontChanged;
        if (canvas)
        {
            canvas.gameObject.SetActive(false);
            Destroy(canvas.gameObject);
        }
        markers?.Release();
        countries?.Release();
        places?.Release();
        markers = null;
        countries = null;
        places = null;
        labels = null;
        loaded = null;
        visible.Clear();
    }

    private void OnFontChanged(Font font)
    {
        if (font == countries?.font || font == places?.font)
            fontChanged = true;
    }

    private void BuildCanvas()
    {
        var root = new GameObject("Подписи карты", typeof(RectTransform), typeof(Canvas));
        root.transform.SetParent(transform, false);
        canvas = root.GetComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceCamera;
        canvas.worldCamera = view;
        canvas.planeDistance = view.nearClipPlane * 1.15f;
        canvas.sortingOrder = 5;
        canvas.pixelPerfect = false;
        markers = new Layer(canvas, "Маркеры");
        countries = new Typeface(canvas, "Страны", new[] { "Georgia", "Times New Roman", "Arial" }, 60);
        places = new Typeface(canvas, "Поселения", new[] { "Arial", "Georgia" }, 38);
    }

    private void ReadLabels()
    {
        using var stream = new MemoryStream(gazetteer.bytes, false);
        using var reader = new BinaryReader(stream, Encoding.UTF8);
        if (reader.ReadUInt32() != 0x314C4657)
            throw new InvalidDataException("Ожидается справочник подписей Warfront WFL1.");

        labels = new Label[reader.ReadInt32()];
        for (int i = 0; i < labels.Length; ++i)
        {
            var label = new Label();
            label.kind = reader.ReadByte();
            label.point = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            label.importance = reader.ReadSingle();
            label.span = reader.ReadSingle();
            float angle = reader.ReadSingle();
            label.title = Encoding.UTF8.GetString(reader.ReadBytes(reader.ReadUInt16()));
            // Нормаль к эллипсоиду WGS84. Смещение высоты уже учтено в вершинах привязки.
            label.normal = new Vector3(label.point.x, label.point.y * 1.0067395f, label.point.z).normalized;
            if (label.kind == Country)
            {
                Vector3 east = Vector3.Cross(label.normal, Vector3.up).normalized;
                Vector3 north = Vector3.Cross(east, label.normal);
                label.axis = east * Mathf.Cos(angle) + north * Mathf.Sin(angle);
                label.maximumAltitude = float.PositiveInfinity;
            }
            else if (label.kind == Village)
                label.maximumAltitude = .058f;
            else if (label.kind == Town)
                label.maximumAltitude = .082f + .07f * label.importance;
            else
                label.maximumAltitude = .11f + 1.2f * Mathf.Pow(label.importance, 4f);
            labels[i] = label;
        }

        loaded = gazetteer;
        fontChanged = true;
    }

    private void LateUpdate()
    {
        Draw(false);
    }

    // Для ручной установки камеры и отдельного снимка без ожидания следующего кадра.
    public void RefreshLabels()
    {
        if (!isActiveAndEnabled)
            return;
        Draw(true);
        Canvas.ForceUpdateCanvases();
    }

    private void Draw(bool immediate)
    {
        if (!globe || !gazetteer || !view || !view.enabled)
        {
            if (canvas)
                canvas.enabled = false;
            return;
        }
        if (!canvas)
            BuildCanvas();
        canvas.enabled = true;
        if (loaded != gazetteer)
        {
            ReadLabels();
            immediate = true;
        }

        var size = new Vector2(view.pixelWidth, view.pixelHeight);
        if (size.x <= 0f || size.y <= 0f)
            return;
        var projection = view.projectionMatrix * view.worldToCameraMatrix * globe.localToWorldMatrix;
        if (fontChanged || immediate || lastSize != size || !lastProjection.Equals(projection))
        {
            if (fontChanged)
            {
                countries.Prepare(labels, true);
                places.Prepare(labels, false);
                fontChanged = false;
            }
            Layout(projection, size, immediate);
            lastProjection = projection;
            lastSize = size;
        }
        else if (!animating)
            return;

        markers.Clear();
        countries.layer.Clear();
        places.layer.Clear();
        animating = false;
        foreach (Label label in visible)
        {
            label.opacity = Mathf.MoveTowards(label.opacity, label.targetOpacity, Time.unscaledDeltaTime * 6f);
            animating |= label.opacity != label.targetOpacity;
            bool country = label.kind == Country;
            if (!country)
                DrawMarker(label);
            (country ? countries : places).Draw(label, country);
        }
        markers.Upload(Texture2D.whiteTexture);
        countries.Upload();
        places.Upload();
    }

    private static float Smooth(float minimum, float maximum, float value)
    {
        return Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(minimum, maximum, value));
    }

    // Обратная проекция лучей в систему координат глобуса.
    // Растянув полярную ось WGS84, проверяем пересечение уже со сферой.
    private readonly struct PlanetDisc
    {
        private const float InversePolarRadius = 1.00336409f;
        private readonly Matrix4x4 inverse;
        private readonly Vector3 observer;
        private readonly float horizon;
        private readonly Vector2 pixelToNdc;
        private readonly Vector2 centre;

        public PlanetDisc(Matrix4x4 projection, Vector2 size, Vector3 eye)
        {
            inverse = projection.inverse;
            observer = new Vector3(eye.x, eye.y * InversePolarRadius, eye.z);
            horizon = observer.sqrMagnitude - .99988f;
            pixelToNdc = new Vector2(2f / size.x, 2f / size.y);
            Vector3 origin = projection.MultiplyPoint(Vector3.zero);
            centre = new Vector2((origin.x + 1f) * .5f * size.x, (origin.y + 1f) * .5f * size.y);
        }

        private bool Contains(float x, float y)
        {
            Vector4 point = inverse * new Vector4(x * pixelToNdc.x - 1f, y * pixelToNdc.y - 1f, 1f, 1f);
            Vector3 ray = new Vector3(point.x, point.y * InversePolarRadius, point.z) - observer * point.w;
            float forward = -Vector3.Dot(observer, ray);
            return forward > 0f && forward * forward >= horizon * ray.sqrMagnitude;
        }

        // Диск выпуклый. Достаточно проверить углы с запасом на обводку.
        public bool Contains(Rect box) =>
            Contains(box.xMin, box.yMin) && Contains(box.xMin, box.yMax) &&
            Contains(box.xMax, box.yMin) && Contains(box.xMax, box.yMax);

        public bool FitCountry(ref Rect box, float maxShift)
        {
            if (Contains(box))
                return true;

            // Сдвиг ограничен, чтобы надпись не уходила на соседнюю территорию.
            Vector2 start = box.center;
            Vector2 shift = Vector2.ClampMagnitude(centre - start, maxShift);
            box.center = start + shift;
            if (!Contains(box))
                return false;

            float low = 0f, high = 1f;
            for (int i = 0; i < 6; ++i)
            {
                float t = (low + high) * .5f;
                box.center = start + t * shift;
                if (Contains(box))
                    high = t;
                else
                    low = t;
            }
            box.center = start + high * shift;
            return true;
        }
    }

    private void Layout(Matrix4x4 projection, Vector2 size, bool immediate)
    {
        Vector3 eye = globe.InverseTransformPoint(view.transform.position);
        float altitude = Mathf.Max(.001f, eye.magnitude - 1f);
        float scale = Mathf.Clamp(size.y / 1000f, .8f, 2.5f);
        float detail = 1f - Smooth(.036f, .35f, altitude);
        float overview = Smooth(.45f, 2.1f, altitude);
        Vector2 half = size * .5f;
        disc = new PlanetDisc(projection, size, eye);
        occupied.Clear();
        printed.Clear();
        visible.Clear();

        foreach (Label label in labels)
        {
            bool previous = label.wasVisible;
            label.wasVisible = false;
            if (altitude >= label.maximumAltitude)
                continue;
            Vector3 sight = eye - label.point;
            float facing = Vector3.Dot(sight, label.normal);
            if (facing <= 0f || facing * facing < .016f * sight.sqrMagnitude)
                continue;
            Vector3 projected = projection.MultiplyPoint(label.point);
            if (Mathf.Abs(projected.x) > 1f || Mathf.Abs(projected.y) > 1f || printed.Contains(label.title))
                continue;

            float incidence = facing / sight.magnitude;
            float alpha = Smooth(.13f, .4f, incidence);
            float threshold = previous && !immediate ? .33f : .45f;
            Vector2 point = half + Vector2.Scale(half, new Vector2(projected.x, projected.y));
            bool country = label.kind == Country;
            Vector2 direction = Vector2.right;
            float spacing = 0f;
            float fontSize;
            float radius = 0f;
            if (country)
            {
                Vector3 tip = projection.MultiplyPoint(label.point + .001f * label.axis);
                var axis = new Vector2((tip.x - projected.x) * half.x, (tip.y - projected.y) * half.y);
                float span = axis.magnitude * 1000f * label.span;
                float em = label.width + .12f * (label.title.Length - 1);
                float room = span / (em * scale);
                alpha *= Smooth(9f, 17f, room) * Smooth(.095f, .23f, altitude);
                alpha *= 1f - Smooth(.75f, 1.4f, span / size.x);
                if (alpha < threshold)
                    continue;
                float angle = Mathf.Clamp(Mathf.Atan2(axis.y, Mathf.Abs(axis.x)) * .7f, -.44f, .44f);
                direction = new Vector2(Mathf.Cos(angle), Mathf.Sin(angle));
                // На общем плане размер зависит прежде всего от площади страны.
                float rank = label.importance;
                float areaWeight = rank * rank;
                float cap = Mathf.Lerp(23f + 14f * rank, 12f + 19.5f * areaWeight * areaWeight, overview);
                cap *= Mathf.Lerp(.5f, 1f, Smooth(.15f, .8f, incidence));
                fontSize = scale * Mathf.Clamp(room * .72f, 15f, Mathf.Max(15f, cap));
                spacing = fontSize * Mathf.Lerp(.08f, .30f, Smooth(20f, 72f, room));
                spacing *= Mathf.Lerp(1f, .55f + .45f * rank, overview);
            }
            else
            {
                alpha *= 1f - Smooth(.74f, 1f, altitude / label.maximumAltitude);
                if (alpha < threshold)
                    continue;
                fontSize = scale * (label.kind == Village ? 13.5f : 14f + 5.5f * label.importance + 3f * detail);
                radius = scale * (label.kind == Village ? 2.5f : 3.2f + label.importance * 2.2f);
            }

            float width = label.width * fontSize + spacing * (label.title.Length - 1);
            float height = fontSize * 1.07f;
            Vector2 bounds = new Vector2(
                Mathf.Abs(direction.x) * width + Mathf.Abs(direction.y) * height,
                Mathf.Abs(direction.y) * width + Mathf.Abs(direction.x) * height);
            label.marker = point;
            label.direction = direction;
            label.fontSize = fontSize;
            label.spacing = spacing;
            label.radius = radius;
            float margin = scale * (country ? 8f : Mathf.Lerp(10f, 5f, detail));
            if (!TryPlace(label, bounds, size, margin, previous, alpha, threshold))
                continue;
            if (immediate)
                label.opacity = label.targetOpacity;
            else if (!previous)
                label.opacity = 0f;
            label.wasVisible = true;
            visible.Add(label);
            printed.Add(label.title);
        }
    }

    private bool TryPlace(Label label, Vector2 bounds, Vector2 size, float margin, bool previous, float alpha, float threshold)
    {
        bool country = label.kind == Country;
        Vector2 marker = label.marker;
        int count = country ? 1 : 4;
        for (int step = 0; step < count; ++step)
        {
            int side = previous && !country ? (step + label.side) % count : step;
            Vector2 pos = marker;
            float gap = label.radius + label.fontSize * .28f;
            if (!country)
            {
                if (side == 0 || side == 1)
                    pos.x += (side == 0 ? 1f : -1f) * (bounds.x * .5f + gap);
                else
                    pos.y += (side == 2 ? 1f : -1f) * (bounds.y * .5f + gap);
            }
            Vector2 min = Vector2.Min(pos - bounds * .5f, marker - Vector2.one * label.radius);
            Vector2 max = Vector2.Max(pos + bounds * .5f, marker + Vector2.one * label.radius);
            Rect box = Rect.MinMaxRect(min.x - margin, min.y - margin, max.x + margin, max.y + margin);
            if (country)
            {
                if (!disc.FitCountry(ref box, Mathf.Min(bounds.x * .42f, label.fontSize * 1.65f)))
                    continue;
                pos = box.center;
            }
            else if (!disc.Contains(box))
                continue;

            float border = margin + Mathf.Min(Mathf.Min(box.xMin, box.yMin), Mathf.Min(size.x - box.xMax, size.y - box.yMax));
            float weight = alpha * Smooth(2f, 15f, border);
            if (weight < threshold)
                continue;
            bool collision = false;
            foreach (Rect other in occupied)
            {
                if (!box.Overlaps(other))
                    continue;
                collision = true;
                break;
            }
            if (collision)
                continue;
            label.position = pos;
            label.side = side;
            // Вес управляет отбором. Остановив камеру, всегда видим читаемый текст.
            label.targetOpacity = Mathf.Lerp(.94f, 1f, Smooth(.33f, .85f, weight));
            occupied.Add(box);
            return true;
        }
        return false;
    }

    private void DrawMarker(Label label)
    {
        Color32 ink = new Color32(72, 43, 41, 245);
        Color32 paper = new Color32(255, 246, 219, 255);
        Color32 core = label.kind == Village ? paper : new Color32(155, 48, 36, 255);
        markers.Disc(label.marker, label.radius + .9f, Fade(paper, label.opacity * .9f));
        markers.Disc(label.marker, label.radius, Fade(ink, label.opacity));
        markers.Disc(label.marker, label.radius * .69f, Fade(core, label.opacity));
        if (label.kind != Village)
            markers.Disc(label.marker, label.radius * .36f, Fade(paper, label.opacity));
    }

    private static Color32 Fade(Color32 value, float opacity)
    {
        value.a = (byte)Mathf.RoundToInt(value.a * opacity);
        return value;
    }

    // Два атласа шрифта и один слой маркеров обслуживают все видимые подписи.
    private sealed class Typeface
    {
        public readonly Layer layer;
        public readonly Font font;
        private readonly int resolution;
        private readonly Dictionary<char, CharacterInfo> glyphs = new Dictionary<char, CharacterInfo>();

        public Typeface(Canvas canvas, string title, string[] families, int size)
        {
            layer = new Layer(canvas, title);
            resolution = size;
            font = Font.CreateDynamicFontFromOSFont(families, size);
        }

        public void Prepare(Label[] entries, bool country)
        {
            var alphabet = new HashSet<char> { '?', ' ' };
            foreach (Label entry in entries)
            {
                if ((entry.kind == Country) != country)
                    continue;
                foreach (char letter in entry.title)
                    alphabet.Add(letter);
            }

            var text = new StringBuilder(alphabet.Count);
            foreach (char letter in alphabet)
                text.Append(letter);
            font.RequestCharactersInTexture(text.ToString(), resolution, FontStyle.Bold);
            glyphs.Clear();
            font.GetCharacterInfo('?', out CharacterInfo fallback, resolution, FontStyle.Bold);
            foreach (char letter in alphabet)
            {
                if (!font.GetCharacterInfo(letter, out CharacterInfo info, resolution, FontStyle.Bold))
                    info = fallback;
                glyphs.Add(letter, info);
            }

            foreach (Label entry in entries)
            {
                if ((entry.kind == Country) != country)
                    continue;
                int advance = 0, top = 0, bottom = 0;
                foreach (char letter in entry.title)
                {
                    CharacterInfo info = glyphs[letter];
                    advance += info.advance;
                    top = Mathf.Max(top, info.maxY);
                    bottom = Mathf.Min(bottom, info.minY);
                }
                entry.width = (float)advance / resolution;
                entry.baseline = -.5f * (top + bottom) / resolution;
            }
        }

        public void Draw(Label entry, bool country)
        {
            Color32 ink = country ? new Color32(32, 29, 25, 253) : new Color32(54, 37, 32, 255);
            if (!country && entry.importance > .74f)
                ink = new Color32(105, 37, 30, 255);
            Color32 halo = country ? new Color32(253, 245, 219, 95) : new Color32(255, 247, 223, 215);
            float margin = Mathf.Max(.75f, entry.fontSize * (country ? .031f : .059f));
            Vector2 baseline = entry.direction;
            Vector2 up = new Vector2(-baseline.y, baseline.x);
            float scale = entry.fontSize / resolution;
            float width = entry.width * entry.fontSize + entry.spacing * (entry.title.Length - 1);
            Vector2 start = entry.position - baseline * (width * .5f) + up * (entry.baseline * entry.fontSize);
            for (int pass = 0; pass <= 4; ++pass)
            {
                Vector2 pen = start;
                if (pass < 4)
                {
                    pen.x += (pass % 2 == 0 ? margin : -margin) * .75f;
                    pen.y += (pass < 2 ? margin : -margin) * .75f;
                }
                // Четыре прохода контура не должны высветлять ещё проявляющиеся буквы.
                Color32 color = pass == 4 ? Fade(ink, entry.opacity) : Fade(halo, entry.opacity * entry.opacity * entry.opacity);
                foreach (char letter in entry.title)
                {
                    CharacterInfo info = glyphs[letter];
                    if (letter != ' ')
                        layer.Glyph(pen, baseline * scale, up * scale, info, color);
                    pen += baseline * (info.advance * scale + entry.spacing);
                }
            }
        }

        public void Upload() => layer.Upload(font.material.mainTexture);

        public void Release()
        {
            layer.Release();
            Destroy(font);
        }
    }

    private sealed class Layer
    {
        private readonly Mesh mesh;
        private readonly CanvasRenderer renderer;
        private readonly List<Vector3> vertices = new List<Vector3>(4096);
        private readonly List<Vector2> uv = new List<Vector2>(4096);
        private readonly List<Color32> colors = new List<Color32>(4096);
        private readonly List<int> triangles = new List<int>(6144);

        public Layer(Canvas parent, string name)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer));
            var rect = (RectTransform)go.transform;
            rect.SetParent(parent.transform, false);
            rect.anchorMin = rect.pivot = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = rect.offsetMax = Vector2.zero;
            renderer = go.GetComponent<CanvasRenderer>();
            renderer.materialCount = 1;
            renderer.SetMaterial(Graphic.defaultGraphicMaterial, 0);
            mesh = new Mesh { name = name };
            mesh.MarkDynamic();
        }

        public void Clear()
        {
            vertices.Clear();
            uv.Clear();
            colors.Clear();
            triangles.Clear();
        }

        public void Glyph(Vector2 origin, Vector2 x, Vector2 y, CharacterInfo glyph, Color32 color)
        {
            int i = vertices.Count;
            Add(origin + x * glyph.minX + y * glyph.minY, glyph.uvBottomLeft, color);
            Add(origin + x * glyph.minX + y * glyph.maxY, glyph.uvTopLeft, color);
            Add(origin + x * glyph.maxX + y * glyph.maxY, glyph.uvTopRight, color);
            Add(origin + x * glyph.maxX + y * glyph.minY, glyph.uvBottomRight, color);
            Triangle(i, i + 1, i + 2);
            Triangle(i, i + 2, i + 3);
        }

        public void Disc(Vector2 point, float radius, Color32 color)
        {
            const int segments = 16;
            int first = vertices.Count;
            for (int i = 0; i < segments; ++i)
            {
                float phase = -2f * Mathf.PI * i / segments;
                Add(point + new Vector2(Mathf.Cos(phase), Mathf.Sin(phase)) * radius, Vector2.zero, color);
                if (i > 1)
                    Triangle(first, first + i - 1, first + i);
            }
        }

        private void Add(Vector2 point, Vector2 texture, Color32 color)
        {
            vertices.Add(point);
            uv.Add(texture);
            colors.Add(color);
        }

        private void Triangle(int a, int b, int c)
        {
            triangles.Add(a);
            triangles.Add(b);
            triangles.Add(c);
        }

        public void Upload(Texture texture)
        {
            if (vertices.Count == 0)
            {
                renderer.Clear();
                return;
            }
            mesh.Clear();
            if (vertices.Count > 65535)
                mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
            mesh.SetVertices(vertices);
            mesh.SetUVs(0, uv);
            mesh.SetColors(colors);
            mesh.SetTriangles(triangles, 0);
            renderer.materialCount = 1;
            renderer.SetMaterial(Graphic.defaultGraphicMaterial, 0);
            renderer.SetTexture(texture);
            renderer.SetMesh(mesh);
        }

        public void Release() => Destroy(mesh);
    }
}
