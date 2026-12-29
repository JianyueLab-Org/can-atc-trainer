using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace AtcTrainer.Core.Nav;

/// <summary>can-controller-client 的配置包（Files/Profiles/情报区）：代替 .sct 提供底图，点和跑道来自 NavData。</summary>
public static partial class ControllerProfile
{
    /// <summary>底图图层名：雷达图按名字分类，GROUND 开头的放大后才画。</summary>
    public const string Boundary = "ARTCC", Airway = "AIRWAY", Ground = "GROUND", RunwayLayer = "RUNWAY";
    private const double RangeNm = 300;

    public static bool Exists(string directory) =>
        File.Exists(Path.Combine(directory, "Profile.xml")) && Directory.Exists(Path.Combine(directory, "Maps"));

    /// <summary>在各配置包里找含有这个机场的；找不到返回 null，坏文件跳过。</summary>
    public static string? FindFor(string airport, string profilesDirectory)
    {
        if (airport.Length == 0 || !Directory.Exists(profilesDirectory)) return null;
        foreach (var directory in Directory.EnumerateDirectories(profilesDirectory).Order(StringComparer.OrdinalIgnoreCase).Where(Exists))
        {
            try
            {
                if (XDocument.Load(Path.Combine(directory, "Airspace.xml")).Descendants("Airport")
                    .Any(a => airport.Equals((string?)a.Attribute("Name"), StringComparison.OrdinalIgnoreCase))) return directory;
            }
            catch (Exception e) when (e is XmlException or IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    /// <summary>几百毫秒，要在后台线程调用。读不到目录时抛 IOException，个别文件坏了记入 Warnings。</summary>
    public static NavDatabase Load(string directory, NavDataFolder nav, LatLon? near = null)
    {
        var lines = new List<MapLine>();
        var labels = new HashSet<MapLabel>();
        var warnings = new List<string>();
        var missing = new SortedSet<string>(StringComparer.Ordinal);
        var maps = new List<(string File, XElement Map)>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(directory, "Maps"), "*.xml", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            try { maps.AddRange(XDocument.Load(file).Descendants("Map").Select(m => (Path.GetFileNameWithoutExtension(file), m))); }
            catch (Exception e) when (e is XmlException or IOException or UnauthorizedAccessException)
            {
                warnings.Add(L.F($"地图 {Path.GetFileName(Path.GetDirectoryName(file))}/{Path.GetFileName(file)} 读不出来。"));
            }
        }
        LatLon? CenterOf(XElement map) => Coordinate((string?)map.Attribute("Center") ?? "");
        // 点名会重复，要先知道大概在哪里才能解析
        var center = near ?? maps.Select(m => CenterOf(m.Map)).FirstOrDefault(c => c is not null);

        foreach (var (file, map) in maps)
        {
            if (((string?)map.Attribute("CustomColourName"))?.StartsWith("Ground_text_", StringComparison.Ordinal) == true)
                foreach (var p in map.Descendants("Point"))
                    if ((string?)p.Attribute("Name") is { Length: > 0 } text && Coordinate(p.Value) is { } spot) labels.Add(new(text, spot));
            if (LayerOf(map, file) is not { } layer) continue;
            foreach (var shape in map.Elements().Where(e => e.Name.LocalName is "Line" or "Infill"))
            {
                var path = Resolve(shape, nav, CenterOf(map) ?? center ?? default, missing);
                for (var i = 1; i < path.Count; i++) lines.Add(new(layer, path[i - 1], path[i]));
                if (shape.Name.LocalName == "Infill" && path.Count > 2) lines.Add(new(layer, path[^1], path[0]));
            }
        }
        if (missing.Count > 0) warnings.Add(L.F($"地图里有 {missing.Count} 个点在导航数据里找不到：{string.Join(' ', missing.Take(8))}{(missing.Count > 8 ? " …" : "")}"));
        return Around(nav, center, Path.GetFileName(Path.TrimEndingDirectorySeparator(directory)).Split(' ')[0], lines, warnings, labels.ToArray());
    }

    /// <summary>只用 NavData、没有底图时也走这里。全球的点太多，只留中心附近的。</summary>
    public static NavDatabase Around(NavDataFolder nav, LatLon? center, string name, IReadOnlyList<MapLine>? lines = null, IReadOnlyList<string>? warnings = null, IReadOnlyList<MapLabel>? labels = null)
    {
        bool Near(LatLon p) => center is { } c && Math.Abs(p.Lat - c.Lat) < RangeNm / 60 && Geo.DistanceNm(p, c) < RangeNm;
        return new NavDatabase
        {
            Name = name, Center = center, Extra = nav, Lines = lines ?? [], Labels = labels ?? [], Warnings = warnings ?? [],
            Points = nav.Points.Where(p => Near(p.Position) && !p.IsLocalizer).ToArray(),
            Runways = nav.Runways.Where(r => Near(r.Threshold)).ToArray(),
            MagneticVariation = center is { } at ? nav.VariationAt(at) : 0
        };
    }

    /// <summary>进离场、进近程序图和最低引导高度有几百张，叠在一起看不清，不载入。五边由雷达图自己画。</summary>
    private static string? LayerOf(XElement map, string file)
    {
        var (type, colour) = ((string?)map.Attribute("Type") ?? "", (string?)map.Attribute("CustomColourName") ?? "");
        if (type.StartsWith("Ground_", StringComparison.Ordinal)) return type is "Ground_RWY" ? RunwayLayer : Ground;
        if (colour.StartsWith("Airway", StringComparison.Ordinal)) return Airway;
        if (colour is "SectorBoundary" or "SectorLow" or "TerminalBoundary" or "AreaPerimeter") return Boundary;
        // 客户端自带的旧版配置包按文件名分
        if (file is "ALL_FIR_BOUNDARIES" or "ALL_TMA_BOUNDARIES") return Boundary;
        if (file == "ALL_RTES_PTS") return Airway;
        if (file == "COASTLINE") return "GEO";
        return null;
    }

    [GeneratedRegex(@"^([+-])(\d+(?:\.\d+)?)([+-])(\d+(?:\.\d+)?)$")] private static partial Regex Pair();

    /// <summary>+40.056287+116.601888（度）或 +400421.000+1163551.000（度分秒）。</summary>
    internal static LatLon? Coordinate(string text)
    {
        if (Pair().Match(text.Trim()) is not { Success: true } m) return null;
        double lat = Degrees(m.Groups[2].Value, 2), lon = Degrees(m.Groups[4].Value, 3);
        if (m.Groups[1].Value == "-") lat = -lat;
        if (m.Groups[3].Value == "-") lon = -lon;
        return Math.Abs(lat) <= 90 && Math.Abs(lon) <= 180 ? new(lat, lon) : null;

        static double Degrees(string text, int digits)
        {
            var value = double.Parse(text, CultureInfo.InvariantCulture);
            var whole = text.Split('.')[0].Length;
            if (whole <= digits) return value;
            if (whole == digits + 2) return Math.Floor(value / 100) + value % 100 / 60;
            return Math.Floor(value / 10000) + Math.Floor(value % 10000 / 100) / 60 + value % 100 / 3600;
        }
    }

    private static List<LatLon> Resolve(XElement shape, NavDataFolder nav, LatLon near, SortedSet<string> missing)
    {
        var words = shape.Elements("Point").Select(p => p.Value)
            .Concat(shape.Nodes().OfType<XText>().Select(t => t.Value))
            .SelectMany(t => t.Split('/', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        var path = new List<LatLon>();
        foreach (var word in words)
        {
            if (Coordinate(word) is { } at) path.Add(at);
            else if (word.Split('.') is [var from, var airway, var to])
            {
                if (Named(from) is not { } a || Named(to) is not { } b) continue;
                path.Add(a);
                if (nav.Along(airway, from, to, a) is { } between) path.AddRange(between.Select(p => p.Position));
                path.Add(b);
            }
            else if (Named(word) is { } point) path.Add(point);
        }
        return path;

        LatLon? Named(string name)
        {
            // 情报区很大，离地图中心可能超过重名判断的距离，改从上一个点找
            name = name.Split(' ')[0]; // “VYK VOR”
            var found = nav.Find(name, path.Count > 0 ? path[^1] : near) ?? nav.Find(name, near);
            if (found is null) missing.Add(name);
            return found?.Position;
        }
    }
}
