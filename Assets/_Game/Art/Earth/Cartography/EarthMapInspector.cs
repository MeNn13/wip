using System;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;

[RequireComponent(typeof(Camera))]
[DefaultExecutionOrder(600)]
[DisallowMultipleComponent]
public sealed class EarthMapInspector : MonoBehaviour
{
    public MeshCollider globe;

    private Camera view;
    private EarthMapQuery query;
    private Canvas panel;
    private RectTransform card;
    private Font serif, sans;
    private Text title, caption, body;
    private EarthMapLines lines;
    private EarthMapLabels labels;
    private Vector2 last;
    private Matrix4x4 lastProjection;
    private bool help;
    private bool failed;
    private bool guideVisible;

    private void OnEnable()
    {
        view = GetComponent<Camera>();
        labels = GetComponent<EarthMapLabels>();
        if (globe) lines = globe.GetComponent<EarthMapLines>();
    }

    private void OnDisable()
    {
        if (panel)
        {
            panel.gameObject.SetActive(false);
            Destroy(panel.gameObject);
        }
        if (serif) Destroy(serif);
        if (sans) Destroy(sans);
        query = null;
        help = failed = guideVisible = false;
    }

    private void LateUpdate()
    {
        var keyboard = Keyboard.current;
        if (keyboard != null)
        {
            if (keyboard.lKey.wasPressedThisFrame && labels) labels.enabled = !labels.enabled;
            if (keyboard.f1Key.wasPressedThisFrame)
            {
                help = !help;
                if (help) ShowGuide();
                else if (panel) panel.enabled = false;
            }
            if (keyboard.escapeKey.wasPressedThisFrame) help = false;
        }
        var mouse = Mouse.current;
        if (help) return;
        if (guideVisible)
        {
            panel.enabled = false;
            guideVisible = false;
        }
        if (mouse == null || !mouse.rightButton.isPressed)
        {
            if (panel) panel.enabled = false;
            return;
        }
        Vector2 cursor = mouse.position.ReadValue();
        Matrix4x4 projection = view.projectionMatrix * view.worldToCameraMatrix;
        if (panel && panel.enabled && (cursor - last).sqrMagnitude < 1f && projection == lastProjection) return;
        lastProjection = projection;
        last = cursor;
        if (!Inspect(cursor) && panel) panel.enabled = false;
    }

    public bool Inspect(Vector2 cursor)
    {
        if (!globe || !view.pixelRect.Contains(cursor) || failed) return false;
        Ray ray = view.ScreenPointToRay(cursor);
        if (!globe.Raycast(ray, out RaycastHit hit, Mathf.Infinity)) return false;
        Vector2 uv = hit.textureCoord;
        if (lines && lines.Grid != null) Refine(ray, lines.Grid, ref uv);
        double lon = uv.x * 360.0 - 180.0;
        double lat = uv.y * 180.0 - 90.0;
        try
        {
            query ??= new EarthMapQuery();
            var sample = query.Sample(lon, lat);
            Show($"{Math.Abs(lat):0.000}° {(lat >= 0 ? "с. ш." : "ю. ш.")}     {Math.Abs(lon):0.000}° {(lon >= 0 ? "в. д." : "з. д.")}",
                sample.Title, sample.Description, 440f);
            return true;
        }
        catch (Exception ex)
        {
            Debug.LogException(ex, this);
            failed = true;
            return false;
        }
    }

    // Коллайдер обзорной сетки задаёт начальную ячейку. Уточняем попадание
    // на реальных треугольниках, по которым проходит векторная линия.
    private void Refine(Ray ray, Vector3[] grid, ref Vector2 uv)
    {
        const int cols = 1440, rows = 720;
        var origin = globe.transform.InverseTransformPoint(ray.origin);
        var dir = globe.transform.InverseTransformVector(ray.direction).normalized;
        int col = Mathf.FloorToInt(uv.x * cols);
        int row = Mathf.FloorToInt((1 - uv.y) * rows);
        float closest = float.PositiveInfinity;
        float parallel = Mathf.Max(.015f, Mathf.Sin(uv.y * Mathf.PI));
        int reach = Mathf.CeilToInt(3f / parallel);
        for (int j = Mathf.Max(0, row - 3); j <= Mathf.Min(rows - 1, row + 3); j++)
        for (int i = col - reach; i <= col + reach; i++)
        {
            int k = (i + cols) % cols;
            int a = j * (cols + 1) + k;
            int b = a + cols + 1;
            if (Intersect(origin,dir,grid[a],grid[a+1],grid[b],ref closest,out float u,out float v))
                uv = new Vector2((k + u) / cols, 1f - (j + v) / rows);
            if (Intersect(origin,dir,grid[b+1],grid[b],grid[a+1],ref closest,out u,out v))
                uv = new Vector2((k + 1f - u) / cols, 1f - (j + 1f - v) / rows);
        }
    }

    private static bool Intersect(Vector3 origin, Vector3 dir, Vector3 a, Vector3 b, Vector3 c,
        ref float closest, out float u, out float v)
    {
        var ab = b - a;
        var ac = c - a;
        var p = Vector3.Cross(dir, ac);
        float d = Vector3.Dot(ab,p);
        u = v = 0f;
        if (Mathf.Abs(d) < 1e-12f) return false;
        var delta = origin - a;
        u = Vector3.Dot(delta,p) / d;
        if (u < 0f || u > 1f) return false;
        var q = Vector3.Cross(delta,ab);
        v = Vector3.Dot(dir,q) / d;
        if (v < 0f || u + v > 1f) return false;
        float distance = Vector3.Dot(ac,q) / d;
        if (distance < 0f || distance >= closest) return false;
        closest = distance;
        return true;
    }

    public void ShowGuide()
    {
        guideVisible = true;
        Show("WARFRONT     /     КАРТА МИРА", "Обозначения и управление",
            "1    Политическая карта с переходом к местности\n" +
            "2    Природные условия и рельеф\n" +
            "3    Грунт     ·     песок охристый, глина красная\n" +
            "4    Погода на 1 января 1930 года\n" +
            "Голубой — дождь, синий — ливень, белый — снег,\n" +
            "сиреневый — метель, рыжий — песчаная буря.\n\n" +
            "Колесо    Масштаб      ЛКМ    Вращение глобуса\n" +
            "Удерживайте ПКМ, чтобы изучить участок.\n" +
            "L    Подписи      T    Знаки покрова      F1    Справка", 500f);
    }

    private void Show(string hint, string name, string text, float width)
    {
        if (!panel) Build();
        panel.enabled = true;
        card.sizeDelta = new Vector2(width, 120);
        caption.text = hint;
        title.text = name;
        body.text = text;
        float top = 43f + Mathf.Max(32, title.preferredHeight);
        body.rectTransform.anchoredPosition = new Vector2(18, -top);
        card.sizeDelta = new Vector2(width, top + body.preferredHeight + 18f);
    }

    private void Build()
    {
        var obj = new GameObject("Сведения о местности", typeof(RectTransform),typeof(Canvas),typeof(CanvasScaler));
        obj.transform.SetParent(transform,false);
        panel = obj.GetComponent<Canvas>();
        panel.renderMode = RenderMode.ScreenSpaceCamera;
        panel.worldCamera = view;
        panel.planeDistance = view.nearClipPlane * 1.08f;
        panel.sortingOrder = 20;
        var scaler = obj.GetComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1600, 900);
        scaler.matchWidthOrHeight = .5f;
        var paper = new GameObject("Справка", typeof(RectTransform), typeof(Image));
        card = paper.GetComponent<RectTransform>();
        card.SetParent(obj.transform,false);
        card.anchorMin = card.anchorMax = card.pivot = Vector2.zero;
        card.anchoredPosition = new Vector2(24,24);
        paper.GetComponent<Image>().color = new Color32(32,43,47,244);
        serif = Font.CreateDynamicFontFromOSFont(new[] { "Georgia", "Times New Roman", "Arial" }, 24);
        sans = Font.CreateDynamicFontFromOSFont(new[] { "Arial", "Segoe UI", "Liberation Sans" }, 16);
        caption = Line("Координаты", sans, 13, 14, new Color32(222,194,139,255));
        title = Line("Место", serif, 23, 34, new Color32(255,249,230,255));
        body = Line("Местность", sans, 16, 75, new Color32(234,236,230,255));
    }

    private Text Line(string label, Font font, int size, int top, Color32 color)
    {
        var obj = new GameObject(label, typeof(RectTransform), typeof(Text));
        var t = obj.GetComponent<Text>();
        var rect = t.rectTransform;
        rect.SetParent(card,false);
        rect.anchorMin = new Vector2(0,1);
        rect.anchorMax = Vector2.one;
        rect.pivot = new Vector2(0,1);
        rect.sizeDelta = new Vector2(-36,450);
        rect.anchoredPosition = new Vector2(18,-top);
        t.font = font;
        t.fontSize = size;
        t.supportRichText = false;
        t.raycastTarget = false;
        t.color = color;
        t.lineSpacing = 1.1f;
        return t;
    }
}
