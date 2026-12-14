using Warfront.Maps;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using UnityEngine;

public enum EarthMapLayer
{
    Country, Relief, Vegetation, Settlement, InlandWater, Sea, Ground, Wetland, Ice, Weather
}

public struct EarthMapBoundary
{
    public double Longitude, Latitude, DistanceKm;
    public EarthMapLayer Layer;
}

public sealed class EarthMapSample
{
    public int CountryId, ReliefCode, VegetationCode, SettlementCode, InlandWaterCode, GroundCode, WeatherCode;
    public int SettlementId, InlandWaterId;
    public string CountryName, CountryCode, SettlementName, InlandWaterName;
    public bool IsSea, IsMarineMask, IsWetland, IsIce;
    public bool IsWater { get { return IsMarineMask || InlandWaterCode > 0; } }

    public string Title
    {
        get
        {
            string place = SettlementCode != 0 && !IsWater ? SettlementName : InlandWaterName;
            if (!string.IsNullOrEmpty(place))
                return string.IsNullOrEmpty(CountryName) ? place : place + " · " + CountryName;
            if (!string.IsNullOrEmpty(CountryName)) return CountryName;
            if (IsSea) return "Море";
            return InlandWaterCode == 0 ? "Суша" : EarthMapQuery.ClassName(EarthMapLayer.InlandWater, InlandWaterCode);
        }
    }

    public string Description
    {
        get
        {
            var text = new StringBuilder(96);
            if (IsSea) Append(text, "Морская акватория");
            else if (InlandWaterCode != 0) Append(text, EarthMapQuery.ClassName(EarthMapLayer.InlandWater, InlandWaterCode));
            else
            {
                Append(text, EarthMapQuery.ClassName(EarthMapLayer.Settlement, SettlementCode));
                Append(text, EarthMapQuery.ClassName(EarthMapLayer.Relief, ReliefCode));
                Append(text, EarthMapQuery.ClassName(EarthMapLayer.Vegetation, VegetationCode));
                Append(text, EarthMapQuery.ClassName(EarthMapLayer.Ground, GroundCode));
                if (IsWetland) Append(text, "Болото");
            }
            if (IsIce) Append(text, "Постоянный лёд");
            Append(text, EarthMapQuery.ClassName(EarthMapLayer.Weather, WeatherCode));
            return text.ToString();
        }
    }

    static void Append(StringBuilder dst, string value)
    {
        if (string.IsNullOrEmpty(value)) return;
        if (dst.Length != 0) dst.Append(" · ");
        dst.Append(value);
    }
}

/// <summary>Читает тайлы полигонов Warfront на ПК. Координаты — WGS84, долгота периодична.</summary>
public sealed class EarthMapQuery : IMapQuery
{
    const int Columns = 120, Rows = 60, LayerCount = 10, Precision = 10000000;
    const int TileDegrees = 3, TileUnits = TileDegrees * Precision;
    const double Rad = Math.PI / 180, RadiusKm = 6371.0088;
    static readonly string[] Files = { "country", "relief", "vegetation", "settlement", "inland", "sea", "ground", "wetland", "ice", "weather" };
    static readonly string[][] Names = {
        null, new [] {"", "Равнина", "Холмы", "Горы"},
        new [] {"", "Открытая местность", "Редколесье", "Лес", "Джунгли"},
        new [] {"", "Деревня", "Малый город", "Большой город"},
        new [] {"", "Природное озеро", "Водохранилище", "Регулируемое озеро"},
        new [] {"", "Море", "Каспийское море"},
        new [] {"", "Обычный грунт", "Рыхлый песок", "Глинистый грунт"},
        new [] {"", "Болото"}, new [] {"", "", "", "", "", "Постоянный лёд"},
        new [] {"", "Ясно", "Дождь", "Ливень", "Снег", "Метель", "Песчаная буря"}
    };
    public static string ClassName(EarthMapLayer layer, int code)
    {
        int i = (int)layer;
        return i >= 0 && i < Names.Length && Names[i] != null && code >= 0 && code < Names[i].Length ? Names[i][code] : "";
    }

    struct Info { public int Value, Id; public string Code, Name; }
    struct Block { public int Part, Offset, Compressed, Raw; }
    sealed class Index { public Info[] Info; public Block[] Tiles; }
    sealed class Tile
    {
        public int[] Words, Starts;
        public int Size { get { return (Words.Length + Starts.Length) * 4 + 128; } }
    }
    sealed class CacheEntry { public Tile Data; public LinkedListNode<int> Node; }
    static readonly Tile EmptyTile = new Tile { Words = new int[0], Starts = new int[0] };
    readonly Index[] indices = new Index[LayerCount];
    readonly Dictionary<int, CacheEntry> cache = new Dictionary<int, CacheEntry>();
    readonly LinkedList<int> recency = new LinkedList<int>();
    readonly string folder;
    readonly object gate = new object();
    readonly int cacheLimit;
    int cacheSize;

    public EarthMapQuery() : this(Path.Combine(Application.streamingAssetsPath, "Warfront", "Regions")) { }
    public EarthMapQuery(string directory, int cacheBytes = 24 * 1024 * 1024)
    {
        if (string.IsNullOrEmpty(directory)) throw new ArgumentException("Нужен каталог Regions.", "directory");
        if (cacheBytes < 0) throw new ArgumentOutOfRangeException("cacheBytes");
        folder = directory;
        cacheLimit = cacheBytes;
        for (int i = 0; i < LayerCount; i++) indices[i] = ReadIndex(Path.Combine(folder, Files[i] + ".wqi"));
    }

    static string ReadString(BinaryReader input)
    {
        int count = input.ReadInt32();
        if (count < 0 || count > 16384) throw new InvalidDataException("Недопустимая длина названия в индексе карты.");
        byte[] bytes = input.ReadBytes(count);
        if (bytes.Length != count) throw new EndOfStreamException();
        return Encoding.UTF8.GetString(bytes);
    }

    static Index ReadIndex(string path)
    {
        using (var input = new BinaryReader(File.OpenRead(path)))
        {
            if (input.ReadUInt32() != 0x49514657 || input.ReadInt32() != 1 || input.ReadInt32() != Columns ||
                input.ReadInt32() != Rows || input.ReadInt32() != Precision)
                throw new InvalidDataException("Неподдерживаемый формат индекса карты: " + path);
            int count = input.ReadInt32();
            if (count < 0 || count > 1000000 || input.ReadInt32() != Columns * Rows)
                throw new InvalidDataException("Повреждена таблица областей: " + path);
            var index = new Index { Info = new Info[count], Tiles = new Block[Columns * Rows] };
            for (int i = 0; i < count; i++)
                index.Info[i] = new Info { Value = input.ReadInt32(), Id = input.ReadInt32(), Code = ReadString(input), Name = ReadString(input) };
            for (int i = 0; i < index.Tiles.Length; i++)
                index.Tiles[i] = new Block { Part = input.ReadInt32(), Offset = input.ReadInt32(), Compressed = input.ReadInt32(), Raw = input.ReadInt32() };
            return index;
        }
    }

    Tile GetTile(int layer, int tile)
    {
        Block block = indices[layer].Tiles[tile];
        if (block.Raw == 0) return EmptyTile;
        int key = layer * Columns * Rows + tile;
        CacheEntry found;
        if (cache.TryGetValue(key, out found))
        {
            recency.Remove(found.Node);
            recency.AddFirst(found.Node);
            return found.Data;
        }
        if (block.Raw < 0 || block.Raw > 128 * 1024 * 1024 || (block.Raw & 3) != 0 || block.Compressed < 1)
            throw new InvalidDataException("Недопустимая длина тайла.");
        string file = Path.Combine(folder, Files[layer] + "-" + block.Part.ToString("00") + ".wqb");
        byte[] raw = new byte[block.Raw];
        using (var input = File.OpenRead(file))
        {
            input.Seek(block.Offset, SeekOrigin.Begin);
            using (var zip = new DeflateStream(input, CompressionMode.Decompress))
            {
                int pos = 0;
                while (pos < raw.Length)
                {
                    int read = zip.Read(raw, pos, raw.Length - pos);
                    if (read == 0) throw new EndOfStreamException("Не удалось прочитать тайл целиком: " + file);
                    pos += read;
                }
            }
        }
        var words = new int[raw.Length / 4];
        if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException("Для этого формата нужен ПК с прямым порядком байтов.");
        Buffer.BlockCopy(raw, 0, words, 0, raw.Length);
        var starts = new List<int>();
        int cursor = 0;
        while (cursor < words.Length)
        {
            if (words.Length - cursor < 6 || (uint)words[cursor] >= indices[layer].Info.Length)
                throw new InvalidDataException("Повреждена запись области.");
            starts.Add(cursor);
            int rings = words[cursor + 5];
            cursor += 6;
            if (rings < 0) throw new InvalidDataException("Недопустимое количество колец.");
            for (int ring = 0; ring < rings; ring++)
            {
                if (cursor >= words.Length) throw new InvalidDataException("В тайле отсутствует кольцо.");
                int vertices = words[cursor++];
                if (vertices < 3 || vertices > (words.Length - cursor) / 2)
                    throw new InvalidDataException("Повреждено кольцо полигона.");
                int x = 0, y = 0;
                for (int i = 0; i < vertices; i++)
                {
                    x += words[cursor]; words[cursor++] = x;
                    y += words[cursor]; words[cursor++] = y;
                }
            }
        }
        var data = new Tile { Words = words, Starts = starts.ToArray() };
        if (data.Size <= cacheLimit)
        {
            while (cacheSize + data.Size > cacheLimit && recency.Last != null)
            {
                int oldKey = recency.Last.Value;
                cacheSize -= cache[oldKey].Data.Size;
                recency.RemoveLast();
                cache.Remove(oldKey);
            }
            cache.Add(key, new CacheEntry { Data = data, Node = recency.AddFirst(key) });
            cacheSize += data.Size;
        }
        return data;
    }

    static double Wrap(double lon)
    {
        lon %= 360;
        if (lon < -180) return lon + 360;
        return lon >= 180 ? lon - 360 : lon;
    }
    static void Validate(double lon, double lat)
    {
        if (double.IsNaN(lon) || double.IsInfinity(lon)) throw new ArgumentOutOfRangeException("longitude");
        if (double.IsNaN(lat) || lat < -90 || lat > 90) throw new ArgumentOutOfRangeException("latitude");
    }
    static int Row(double lat) { return Math.Min(Rows - 1, Math.Max(0, (int)Math.Floor((lat + 90) / TileDegrees))); }
    static int Column(double lon) { return Math.Min(Columns - 1, Math.Max(0, (int)Math.Floor((lon + 180) / TileDegrees))); }

    // Для отверстий используется правило чётности. На общей границе приоритет у последнего объекта исходного слоя.
    static bool Contains(int[] v, int start, double x, double y)
    {
        if (x < v[start+1] || x > v[start+3] || y < v[start+2] || y > v[start+4]) return false;
        int rings = v[start+5];
        if (rings == 0) return true;
        bool inside = false;
        int p = start + 6;
        for (int k = 0; k < rings; k++)
        {
            int n = v[p++], last = p + (n-1) * 2;
            double ax = v[last], ay = v[last+1];
            for (int i = 0; i < n; i++)
            {
                double bx = v[p++], by = v[p++], dx = bx-ax, dy = by-ay;
                if (x >= Math.Min(ax,bx) && x <= Math.Max(ax,bx) && y >= Math.Min(ay,by) && y <= Math.Max(ay,by) &&
                    Math.Abs((x-ax)*dy-(y-ay)*dx) <= 0.00001 * (Math.Abs(dx)+Math.Abs(dy))) return true;
                if ((ay > y) != (by > y) && x < (bx-ax)*(y-ay)/(by-ay)+ax) inside = !inside;
                ax = bx; ay = by;
            }
        }
        return inside;
    }

    Info Value(int layer, double longitude, double latitude)
    {
        double lon = Wrap(longitude);
        int row = Row(latitude), col = Column(lon);
        var tile = GetTile(layer, row*Columns+col);
        double x = (lon - (col*TileDegrees-180)) * Precision;
        double y = (latitude - (row*TileDegrees-90)) * Precision;
        for (int i = tile.Starts.Length-1; i >= 0; i--)
        {
            int start = tile.Starts[i];
            if (Contains(tile.Words, start, x, y)) return indices[layer].Info[tile.Words[start]];
        }
        return default(Info);
    }

    public EarthMapSample Sample(double longitude, double latitude)
    {
        Validate(longitude, latitude);
        lock (gate)
        {
            var country = Value((int)EarthMapLayer.Country, longitude, latitude);
            var settlement = Value((int)EarthMapLayer.Settlement, longitude, latitude);
            var water = Value((int)EarthMapLayer.InlandWater, longitude, latitude);
            int marine = Value((int)EarthMapLayer.Sea, longitude, latitude).Value;
            return new EarthMapSample {
                CountryId = country.Id, CountryCode = country.Code ?? "", CountryName = country.Name ?? "",
                ReliefCode = Value((int)EarthMapLayer.Relief, longitude, latitude).Value,
                VegetationCode = Value((int)EarthMapLayer.Vegetation, longitude, latitude).Value,
                SettlementCode = settlement.Value, SettlementId = settlement.Id, SettlementName = settlement.Name ?? "",
                InlandWaterCode = water.Value, InlandWaterId = water.Id, InlandWaterName = water.Name ?? "",
                IsSea = marine == 1, IsMarineMask = marine != 0,
                GroundCode = Value((int)EarthMapLayer.Ground, longitude, latitude).Value,
                IsWetland = Value((int)EarthMapLayer.Wetland, longitude, latitude).Value != 0,
                IsIce = Value((int)EarthMapLayer.Ice, longitude, latitude).Value != 0,
                WeatherCode = Value((int)EarthMapLayer.Weather, longitude, latitude).Value
            };
        }
    }

    // Измеряет расстояние на сфере до отрезков границы исходного полигона в WGS84.
    public bool TryNearestBoundary(EarthMapLayer layer, double longitude, double latitude, double maxDistanceKm,
                                   out EarthMapBoundary result)
    {
        Validate(longitude, latitude);
        if ((uint)layer >= LayerCount) throw new ArgumentOutOfRangeException("layer");
        if (double.IsNaN(maxDistanceKm) || double.IsInfinity(maxDistanceKm) || maxDistanceKm < 0)
            throw new ArgumentOutOfRangeException("maxDistanceKm");
        lock (gate)
        {
            double lon = Wrap(longitude);
            double maximum = Math.Min(maxDistanceKm, Math.PI * RadiusKm);
            double radius = Math.Min(4, maximum);
            do
            {
                var search = new Search(this, (int)layer, lon, latitude, radius);
                if (search.Find(out result)) return true;
                if (radius >= maximum) return false;
                radius = Math.Min(maximum, radius * 4);
            } while (true);
        }
    }

    sealed class Search
    {
        readonly EarthMapQuery owner;
        readonly int layer;
        readonly double lon, lat, cosine, deltaLon, deltaLat;
        double best;
        bool hit;
        EarthMapBoundary result;

        public Search(EarthMapQuery owner, int layer, double lon, double lat, double radius)
        {
            this.owner = owner; this.layer = layer; this.lon = lon; this.lat = lat; this.best = radius;
            cosine = Math.Cos(lat*Rad);
            double cap = radius/RadiusKm;
            deltaLat = cap / Rad + 1e-10;
            deltaLon = cap >= (90-Math.Abs(lat))*Rad || cosine < 1e-12 ? 180 :
                Math.Asin(Math.Min(1, Math.Sin(cap)/cosine))/Rad + 1e-10;
        }

        public bool Find(out EarthMapBoundary boundary)
        {
            int first = (int)Math.Floor((lon-deltaLon+180)/TileDegrees);
            int last = Math.Min(first+Columns-1,(int)Math.Floor((lon+deltaLon+180)/TileDegrees));
            for (int row = Row(lat-deltaLat); row <= Row(lat+deltaLat); row++)
            for (int logical = first; logical <= last; logical++)
            {
                int col = ((logical % Columns)+Columns)%Columns;
                double left = TileDegrees*logical-180, bottom = TileDegrees*row-90;
                var tile = owner.GetTile(layer,row*Columns+col);
                double xmax = (lon+deltaLon-left)*Precision, xmin = (lon-deltaLon-left)*Precision;
                double ymax = (lat+deltaLat-bottom)*Precision, ymin = (lat-deltaLat-bottom)*Precision;
                foreach (int start in tile.Starts)
                {
                    var v = tile.Words;
                    if (v[start+1] > xmax || v[start+3] < xmin || v[start+2] > ymax || v[start+4] < ymin) continue;
                    int rings = v[start+5], p = start+6;
                    if (rings == 0)
                    {
                        Edge(left,bottom,left+TileDegrees,bottom); Edge(left+TileDegrees,bottom,left+TileDegrees,bottom+TileDegrees);
                        Edge(left+TileDegrees,bottom+TileDegrees,left,bottom+TileDegrees); Edge(left,bottom+TileDegrees,left,bottom);
                    }
                    for (int r = 0; r < rings; r++)
                    {
                        int n = v[p++], k = p+(n-1)*2;
                        double ax=left+(double)v[k]/Precision, ay=bottom+(double)v[k+1]/Precision;
                        for (int j=0; j<n; j++)
                        {
                            double bx=left+(double)v[p++]/Precision, by=bottom+(double)v[p++]/Precision;
                            Edge(ax,ay,bx,by); ax=bx; ay=by;
                        }
                    }
                }
            }
            boundary = result;
            return hit;
        }

        // Начальная проекция на касательную плоскость даёт параметр точки на отрезке.
        // Итерации Ньютона уточняют его по сферическому расстоянию вдоль исходного отрезка.
        void Edge(double ax, double ay, double bx, double by)
        {
            if (Math.Max(ax,bx)<lon-deltaLon || Math.Min(ax,bx)>lon+deltaLon ||
                Math.Max(ay,by)<lat-deltaLat || Math.Min(ay,by)>lat+deltaLat) return;
            if ((ay == 90 && by == 90) || (ay == -90 && by == -90)) return;
            double dx=bx-ax, dy=by-ay, px=dx*cosine;
            double len2=px*px+dy*dy;
            if (len2 < 1e-28) return;
            double t = Clamp(((lon-ax)*cosine*px+(lat-ay)*dy)/len2);
            double dl=dx*Rad, dp=dy*Rad, sl=Math.Sin(lat*Rad);
            for (int i=0; i<4; i++)
            {
                double p=(ay+t*dy)*Rad, d=(ax+t*dx-lon)*Rad;
                double sp=Math.Sin(p), cp=Math.Cos(p), cd=Math.Cos(d), sd=Math.Sin(d);
                double first=sl*cp*dp-cosine*(sp*dp*cd+cp*sd*dl);
                double second=-sl*sp*dp*dp+cosine*(-cp*cd*(dp*dp+dl*dl)+2*sp*sd*dp*dl);
                if (second>=-1e-22) break;
                double next=Clamp(t-first/second);
                if (Math.Abs(next-t)<1e-10) break;
                t=next;
            }
            double d0=Distance(ax,ay), d1=Distance(bx,by), distance=Distance(ax+t*dx,ay+t*dy);
            if (d0<distance) { t=0; distance=d0; }
            if (d1<distance) { t=1; distance=d1; }
            if (distance>best+1e-9) return;

            // Пробные точки по обе стороны отличают границу классов от технической линии.
            // Это также сохраняет реальные границы, идущие точно по меридиану или параллели.
            double inside=Math.Max(.001,Math.Min(.999,t));
            double x=ax+inside*dx, y=ay+inside*dy;
            double scale=4e-7/Math.Sqrt(dx*dx+dy*dy);
            double nx=-dy*scale, ny=dx*scale;
            var a=owner.Value(layer,x+nx,Math.Max(-90,Math.Min(90,y+ny)));
            var b=owner.Value(layer,x-nx,Math.Max(-90,Math.Min(90,y-ny)));
            if (a.Value==b.Value && a.Id==b.Id) return;
            best=distance; hit=true;
            result=new EarthMapBoundary { Layer=(EarthMapLayer)layer, Longitude=Wrap(ax+t*dx), Latitude=ay+t*dy, DistanceKm=distance };
        }

        double Distance(double x, double y)
        {
            double sp=Math.Sin((y-lat)*Rad*.5), sd=Math.Sin((x-lon)*Rad*.5);
            double h=sp*sp+cosine*Math.Cos(y*Rad)*sd*sd;
            return 2*RadiusKm*Math.Asin(Math.Min(1,Math.Sqrt(Math.Max(0,h))));
        }
        static double Clamp(double t) { return Math.Max(0,Math.Min(1,t)); }
    }
}
