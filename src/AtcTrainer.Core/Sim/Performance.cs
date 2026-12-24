using AtcTrainer.Core.Scenarios;

namespace AtcTrainer.Core.Sim;

internal enum Regime { Climb, Cruise, Descent }

/// <summary>一种机型的性能。优先用剧本的 PERFAC，其次机型库，再没有才按大类给默认值。</summary>
internal sealed class Performance
{
    private readonly PerformanceRow[] _rows;
    /// <summary>五边最后进近速度。</summary>
    public double ApproachIas { get; }
    public double MaxIas { get; }

    private Performance(IEnumerable<PerformanceRow> rows, double approach, double max)
    {
        _rows = rows.OrderBy(r => r.FlightLevel).ToArray();
        ApproachIas = approach;
        MaxIas = max;
    }

    private static readonly PerformanceRow[] Jet =
    [
        new(30, 200, 220, 200, 0, 0, 0, 2500, 1300), new(50, 220, 250, 220, 0, 0, 0, 2500, 1500),
        new(100, 250, 250, 250, 0, 0, 0, 2300, 1800), new(150, 295, 300, 290, 0, 0, 0, 2100, 2200),
        new(250, 295, 300, 290, 0, 0, 0, 1600, 2300), new(300, 0, 0, 0, .76, .78, .77, 1400, 2200),
        new(400, 0, 0, 0, .78, .79, .78, 900, 2000),
    ];
    private static readonly PerformanceRow[] TurboProp =
    [
        new(30, 150, 180, 170, 0, 0, 0, 1500, 1000), new(100, 170, 210, 220, 0, 0, 0, 1300, 1500),
        new(250, 160, 200, 220, 0, 0, 0, 700, 1500),
    ];
    private static readonly PerformanceRow[] Light =
    [
        new(0, 75, 105, 100, 0, 0, 0, 700, 500), new(100, 75, 100, 100, 0, 0, 0, 400, 500),
    ];

    private static readonly string[] LightTypes = ["C15", "C17", "C18", "C20", "C21", "P28", "PA2", "PA3", "PA4", "SR2", "DA2", "DA4", "BE3", "BE5", "BE7", "M20", "AA5"];
    private static readonly string[] TurboPropTypes = ["AT4", "AT7", "DH8", "SF3", "SB2", "B190", "BE2", "C208", "PC12", "MA60", "AN2", "D328", "E120", "JS"];
    private static readonly string[] HeavyTypes = ["A30", "A31", "A33", "A34", "A35", "A38", "B74", "B76", "B77", "B78", "MD1", "DC10", "IL96"];

    /// <summary>从 “A321/L”“H/B772/L” 里取机型代码。</summary>
    public static string CleanType(string? type) =>
        (type ?? "").Trim().ToUpperInvariant().Split('/').FirstOrDefault(p => p.Length >= 3) ?? "";

    public static Performance For(string type, IReadOnlyList<PerformanceTable> tables)
    {
        type = CleanType(type);
        bool Is(string[] prefixes) => prefixes.Any(p => type.StartsWith(p, StringComparison.Ordinal));
        var (rows, approach, max) = Is(LightTypes) ? (Light, 70.0, 160.0)
            : Is(TurboPropTypes) ? (TurboProp, 115.0, 260.0)
            : (Jet, Is(HeavyTypes) ? 145.0 : 137.0, 350.0);
        var table = tables.FirstOrDefault(t => t.Rows.Count > 0 && CleanType(t.Type) == type);
        return new Performance(table?.Rows ?? Library.Value.GetValueOrDefault(type) ?? rows, approach, max);
    }

    /// <summary>EuroScope 社区的机型性能库，格式与剧本的 PERFAC / PERFLINE 相同。</summary>
    private static readonly Lazy<Dictionary<string, PerformanceRow[]>> Library = new(() =>
    {
        var types = new Dictionary<string, List<PerformanceRow>>(StringComparer.Ordinal);
        using var reader = new StreamReader(typeof(Performance).Assembly.GetManifestResourceStream("AircraftPerformance.txt")!);
        List<PerformanceRow>? current = null;
        while (reader.ReadLine() is { } line)
        {
            var f = line.Split(':');
            if (f[0] == "PERFAC" && f.Length > 1) types[f[1].Trim()] = current = [];
            else if (f[0] == "PERFLINE" && f.Length >= 10 && current is not null)
            {
                var v = f.Skip(1).Take(9).Select(x => double.TryParse(x, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : 0).ToArray();
                current.Add(new((int)v[0], v[1], v[2], v[3], v[4], v[5], v[6], v[7], v[8]));
            }
        }
        return types.Where(t => t.Value.Count > 0).ToDictionary(t => t.Key, t => t.Value.ToArray());
    });

    public double Ias(Regime regime, double feet) => Interpolate(feet, r =>
    {
        var (ias, mach) = regime switch
        {
            Regime.Climb => (r.ClimbIas, r.ClimbMach),
            Regime.Descent => (r.DescentIas, r.DescentMach),
            _ => (r.CruiseIas, r.CruiseMach)
        };
        if (ias > 0) return ias;
        if (mach > 1) mach /= 100; // PERFLINE 原文 078 = M0.78
        return mach > 0 ? Atmosphere.MachToIas(mach, feet) : 250;
    });

    public double Fpm(bool climb, double feet)
    {
        var fpm = Interpolate(feet, r => climb ? r.ClimbFpm : r.DescentFpm);
        return fpm > 0 ? fpm : 1500;
    }

    private double Interpolate(double feet, Func<PerformanceRow, double> value)
    {
        var level = feet / 100;
        if (level <= _rows[0].FlightLevel) return value(_rows[0]);
        for (var i = 1; i < _rows.Length; i++)
        {
            if (level > _rows[i].FlightLevel) continue;
            double low = _rows[i - 1].FlightLevel, high = _rows[i].FlightLevel;
            var t = high > low ? (level - low) / (high - low) : 1;
            return value(_rows[i - 1]) * (1 - t) + value(_rows[i]) * t;
        }
        return value(_rows[^1]);
    }
}
