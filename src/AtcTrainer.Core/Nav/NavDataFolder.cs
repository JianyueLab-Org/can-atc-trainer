using System.Globalization;
using System.Text;

namespace AtcTrainer.Core.Nav;

/// <summary>
/// can-controller-client 的 Files/NavData（FSBuild 格式）：全球航路点、机场跑道、航路和进离场程序。
/// 资料声明不得再分发，所以只读用户电脑上已有的那份，不随本程序发布。
/// </summary>
public sealed class NavDataFolder
{
    private const double Cap = 500; // 海里。全球重名点很多，离得太远的不是同一个
    private readonly string _directory;
    private readonly ILookup<string, NavPoint> _points;
    private readonly ILookup<string, IReadOnlyList<NavPoint>> _airways;
    private readonly List<(LatLon Position, double Variation)> _variations = [];
    private readonly Dictionary<string, IReadOnlyList<Procedure>> _procedures = new(StringComparer.OrdinalIgnoreCase);

    public string Directory => _directory;
    public string Cycle { get; } = "";
    public IReadOnlyList<NavPoint> Points { get; }
    public IReadOnlyList<Runway> Runways { get; }

    public static bool Exists(string directory) => File.Exists(Path.Combine(directory, "ints.txt")) && File.Exists(Path.Combine(directory, "apts.txt"));

    /// <summary>几十 MB，要在后台线程调用。读不到文件时抛 IOException。</summary>
    public NavDataFolder(string directory)
    {
        _directory = directory;
        var points = new HashSet<NavPoint>();
        foreach (var line in Lines("ints.txt"))
            if (Fixed(line) is { } at) points.Add(new(Name(line), at, NavKind.Fix));
        foreach (var line in Lines("navs.txt"))
            if (Fixed(line) is { } at) points.Add(new(Name(line), at, line.AsSpan(77).TrimStart().StartsWith("NDB") ? NavKind.Ndb : NavKind.Vor) { IsLocalizer = Localizer(line) });

        var runways = new List<Runway>();
        foreach (var line in Lines("apts.txt")) ReadAirport(line, points, runways);
        Points = [.. points];
        Runways = runways;
        _points = Points.ToLookup(p => p.Name, StringComparer.OrdinalIgnoreCase);
        _airways = ReadAirways().ToLookup(a => a.Name, a => a.Points, StringComparer.OrdinalIgnoreCase);
        if (Lines("cycle_info.txt").FirstOrDefault(l => l.StartsWith("AIRAC")) is { } cycle) Cycle = cycle.Split(':')[^1].Trim();
    }

    private IEnumerable<string> Lines(string file)
    {
        var path = Path.Combine(_directory, file);
        return File.Exists(path) ? File.ReadLines(path, Encoding.Latin1).Where(l => l.Length > 0 && l[0] != ';') : [];
    }

    private static string Name(string line) => line[..line.IndexOf(' ')];

    private static bool Localizer(string line) => line[77..].Split(' ', StringSplitOptions.RemoveEmptyEntries) is ["VOR", var mhz, ..]
        && Number(mhz, out var f) && f < 112 && (int)Math.Floor(f * 10 + 1e-6) % 2 == 1;

    private static bool Number(ReadOnlySpan<char> text, out double value) => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    private static LatLon? Fixed(string line) =>
        line.Length >= 77 && line[0] != ' ' && Number(line.AsSpan(50, 13), out var lat) && Number(line.AsSpan(63, 14), out var lon) ? new(lat, lon) : null;

    // ZBAA  CAPITAL  115 40.073333 116.598333  01_12467_40.058914_116.617658_001_108.50 …
    private void ReadAirport(string line, HashSet<NavPoint> points, List<Runway> runways)
    {
        var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var first = Array.FindIndex(words, w => w.Count(c => c == '_') == 5);
        var end = first < 0 ? words.Length : first;
        if (end < 4 || !Number(words[end - 2], out var lat) || !Number(words[end - 1], out var lon)) return;
        var icao = words[0];
        points.Add(new(icao, new(lat, lon), NavKind.Airport));
        var parsed = new List<(string Id, double Feet, LatLon At, double Magnetic)>();
        foreach (var word in words.Skip(end))
        {
            var f = word.Split('_');
            if (f.Length == 6 && Number(f[1], out var feet) && Number(f[2], out var y) && Number(f[3], out var x) && Number(f[4], out var magnetic))
                parsed.Add((f[0], feet, new(y, x), magnetic));
        }
        var variation = new List<double>();
        foreach (var r in parsed)
        {
            var other = parsed.Find(o => o.Id == Opposite(r.Id));
            var paired = other.Id is not null && Geo.DistanceNm(r.At, other.At) > 0.2;
            // 找不到另一头时先用磁航向凑合，只影响画图
            var far = paired ? other.At : Geo.Destination(r.At, r.Magnetic, r.Feet / 6076.12);
            runways.Add(new Runway(icao, r.Id, r.At, far));
            if (paired) variation.Add(Geo.TurnDelta(r.Magnetic, Geo.BearingTrue(r.At, other.At)));
        }
        if (variation.Count > 0) _variations.Add((new(lat, lon), variation.Order().ElementAt(variation.Count / 2)));
    }

    private static string Opposite(string id)
    {
        var digits = id.TrimEnd('L', 'R', 'C');
        if (!int.TryParse(digits, out var n)) return "";
        var side = id[digits.Length..] switch { "L" => "R", "R" => "L", var s => s };
        return ((n + 17) % 36 + 1).ToString("00") + side;
    }

    // 同一代号在世界各地都有，序号却连着排；相邻两点隔得太远就断开
    private List<(string Name, IReadOnlyList<NavPoint> Points)> ReadAirways()
    {
        var airways = new List<(string, IReadOnlyList<NavPoint>)>();
        var name = "";
        List<NavPoint> current = [];
        foreach (var line in Lines("awys.txt"))
        {
            var w = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (w.Length < 5 || !Number(w[3], out var lat) || !Number(w[4], out var lon)) continue;
            var point = new NavPoint(w[2], new(lat, lon), NavKind.Fix);
            if (w[0] != name || current.Count > 0 && Geo.DistanceNm(current[^1].Position, point.Position) > Cap) airways.Add((name = w[0], current = []));
            current.Add(point);
        }
        return airways;
    }

    public NavPoint? Find(string name, LatLon near) =>
        _points[name.Trim()].MinBy(p => Geo.DistanceNm(p.Position, near)) is { } p && Geo.DistanceNm(p.Position, near) <= Cap ? p : null;

    /// <summary>沿 airway 从 from 到 to 之间的点（不含两端）；连不上返回 null。</summary>
    public IReadOnlyList<NavPoint>? Along(string airway, string from, string to, LatLon near)
    {
        foreach (var points in _airways[airway].OrderBy(a => a.Min(p => Geo.DistanceNm(p.Position, near))))
        {
            var (a, b) = (Index(points, from), Index(points, to));
            if (a < 0 || b < 0) continue;
            return a < b ? points.Skip(a + 1).Take(b - a - 1).ToArray() : points.Skip(b + 1).Take(a - b - 1).Reverse().ToArray();
        }
        return null;

        static int Index(IReadOnlyList<NavPoint> points, string name)
        {
            for (var i = 0; i < points.Count; i++) if (points[i].Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return i;
            return -1;
        }
    }

    public bool IsAirway(string name) => _airways.Contains(name);

    /// <summary>离 near 最近的机场的磁差，东正西负。由跑道的真、磁航向算出。</summary>
    public double VariationAt(LatLon near) => _variations.Count == 0 ? 0 : _variations.MinBy(v => Geo.DistanceNm(v.Position, near)).Variation;

    /// <summary>一个机场的进离场程序，每条跑道一份。第一次用到时才读，之后缓存。</summary>
    public IReadOnlyList<Procedure> ProceduresAt(string airport)
    {
        if (airport.Length == 0) return [];
        if (_procedures.TryGetValue(airport, out var known)) return known;
        return _procedures[airport] = [.. Read("sids.txt", ProcedureKind.Sid), .. Read("stars.txt", ProcedureKind.Star)];

        IEnumerable<Procedure> Read(string file, ProcedureKind kind)
        {
            var section = Lines(file).SkipWhile(l => !(l[0] == '[' && l.Trim('[', ']', ' ').Equals(airport, StringComparison.OrdinalIgnoreCase)))
                .Skip(1).TakeWhile(l => l[0] != '[').ToArray();
            var runways = section.Where(l => l.StartsWith("T ")).Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .Where(w => w.Length > 3).DistinctBy(w => w[1]).ToDictionary(w => w[1], w => w[3].Split(','));
            foreach (var group in section.Where(l => !l.StartsWith("T ")).Select(ReadFix).OfType<(string Procedure, string Runways, RouteLeg Leg)>().GroupBy(f => f.Procedure))
            {
                var name = group.Key.Split('.')[^1]; // 过渡.程序
                foreach (var runway in runways.GetValueOrDefault(name) ?? [""])
                {
                    var legs = new List<RouteLeg>();
                    foreach (var f in group.Where(f => f.Runways == "---" || f.Runways.Split(',').Contains(runway)))
                        if (legs.Count > 0 && legs[^1].Name == f.Leg.Name) legs[^1] = f.Leg.Altitude is null ? legs[^1] : f.Leg;
                        else legs.Add(f.Leg);
                    if (legs.Count > 0) yield return new Procedure(kind, airport.ToUpperInvariant(), runway, name, legs.Select(l => l.Name).ToArray()) { Legs = legs };
                }
            }
        }
    }

    // AVBO7X          AA122                 7880+  01           39.478833   116.452917
    private static (string, string, RouteLeg)? ReadFix(string line)
    {
        if (line.Length < 70 || line[0] == ' ' || line[16] == ' ') return null;
        var w = line[38..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (w.Length < 4 || !Number(w[2], out var lat) || !Number(w[3], out var lon)) return null;
        var kind = w[0][^1] is '+' or '-' ? w[0][^1] : '=';
        ProcedureAltitude? altitude = Number(w[0].TrimEnd('+', '-'), out var feet) && feet > 0 ? new(feet, kind) : null;
        return (Name(line), w[1], new RouteLeg(line[16..22].Trim().Split('/')[0], new(lat, lon)) { Altitude = altitude });
    }
}
