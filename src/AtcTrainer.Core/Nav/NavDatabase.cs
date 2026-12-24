namespace AtcTrainer.Core.Nav;

/// <summary>从 EuroScope 扇区文件（.sct，同名 .ese 若存在一并读）载入的导航数据。</summary>
public sealed class NavDatabase
{
    public string Name { get; init; } = "";
    /// <summary>磁差，东正西负：真 = 磁 + 磁差。</summary>
    public double MagneticVariation { get; set; }
    public IReadOnlyList<NavPoint> Points { get; init; } = [];
    public IReadOnlyList<Runway> Runways { get; init; } = [];
    public IReadOnlyList<Procedure> Procedures { get; init; } = [];
    public IReadOnlyList<MapLine> Lines { get; init; } = [];
    public IReadOnlyList<MapLabel> Labels { get; init; } = [];
    public LatLon? Center { get; init; }
    /// <summary>can-controller-client 的导航数据，扇区里没有的点、跑道、程序从这里补。</summary>
    public NavDataFolder? Extra { get; set; }
    /// <summary>有没有任何可以解析航路点的数据。</summary>
    public bool IsEmpty => Points.Count == 0 && Extra is null;
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>Lines 里出现过的图层名，按文件里的先后。</summary>
    public IReadOnlyList<string> Layers => _layers ??= Lines.Select(l => l.Layer).Distinct().ToList();

    private IReadOnlyList<string>? _layers;
    private ILookup<string, NavPoint>? _pointsByName;
    private ILookup<string, Runway>? _runwaysById;

    /// <summary>重名时取离 near 最近的。</summary>
    public NavPoint? Find(string name, LatLon near)
    {
        _pointsByName ??= Points.ToLookup(p => p.Name, StringComparer.OrdinalIgnoreCase);
        return _pointsByName[name.Trim()].MinBy(p => Geo.DistanceNm(p.Position, near)) ?? Extra?.Find(name, near);
    }

    /// <summary>airport 为空则按 near 取最近的同号跑道。id 容忍缺前导零。</summary>
    public Runway? FindRunway(string? airport, string id, LatLon near)
    {
        _runwaysById ??= Runways.ToLookup(r => RunwayKey(r.Id), StringComparer.OrdinalIgnoreCase);
        return _runwaysById[RunwayKey(id)]
            .Where(r => string.IsNullOrWhiteSpace(airport) || r.Airport.Equals(airport.Trim(), StringComparison.OrdinalIgnoreCase))
            .MinBy(r => Geo.DistanceNm(r.Threshold, near)) ?? FindExtra();

        Runway? FindExtra() => Extra?.Runways.Where(r => RunwayKey(r.Id).Equals(RunwayKey(id), StringComparison.OrdinalIgnoreCase)
                && (string.IsNullOrWhiteSpace(airport) ? Geo.DistanceNm(r.Threshold, near) < 100 : r.Airport.Equals(airport.Trim(), StringComparison.OrdinalIgnoreCase)))
            .MinBy(r => Geo.DistanceNm(r.Threshold, near));
    }

    /// <summary>某机场的程序：带高度的在前，扇区里的在后。</summary>
    public IEnumerable<Procedure> ProceduresAt(string airport) =>
        (Extra?.ProceduresAt(airport) ?? []).Concat(Procedures.Where(p => airport.Length == 0 || p.Airport.Equals(airport, StringComparison.OrdinalIgnoreCase)));

    internal static string RunwayKey(string id) => id.Trim().TrimStart('0');

    /// <summary>读不到文件时抛 IOException；内容有问题的行跳过并记入 Warnings。</summary>
    public static NavDatabase Load(string sctPath)
    {
        var esePath = Path.ChangeExtension(sctPath, ".ese");
        return SectorFileReader.Parse(TextFile.Read(sctPath), File.Exists(esePath) ? TextFile.Read(esePath) : null,
            Path.GetFileNameWithoutExtension(sctPath));
    }

    public static NavDatabase Parse(string sct, string? ese = null, string name = "") => SectorFileReader.Parse(sct, ese, name);
}
