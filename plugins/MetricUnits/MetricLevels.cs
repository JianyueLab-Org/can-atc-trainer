namespace MetricUnits;

/// <summary>
/// 中国公制飞行高度层（RVSM 配备，AIP ENR 1.7 公开表）。表内高度用表值换算（8400 米 = 27600 英尺），
/// 两层之间线性插值：爬升经过高度层时读数连续，且米 → 英尺 → 米能还原。与 0.3048 直接换算最多差十几米。
/// </summary>
public static class MetricLevels
{
    /// <summary>（米，英尺），从低到高；最低两档是本插件补的，便于低高度步进。</summary>
    public static readonly IReadOnlyList<(int Metres, int Feet)> Table =
    [
        (0, 0), (300, 1000),
        (600, 2000), (900, 3000), (1200, 3900), (1500, 4900), (1800, 5900), (2100, 6900), (2400, 7900),
        (2700, 8900), (3000, 9800), (3300, 10800), (3600, 11800), (3900, 12800), (4200, 13800), (4500, 14800),
        (4800, 15700), (5100, 16700), (5400, 17700), (5700, 18700), (6000, 19700), (6300, 20700), (6600, 21700),
        (6900, 22600), (7200, 23600), (7500, 24600), (7800, 25600), (8100, 26600), (8400, 27600), (8900, 29100),
        (9200, 30100), (9500, 31100), (9800, 32100), (10100, 33100), (10400, 34100), (10700, 35100), (11000, 36100),
        (11300, 37100), (11600, 38100), (11900, 39100), (12200, 40100), (12500, 41100), (13100, 43000),
        (13700, 44900), (14300, 46900), (14900, 48900),
    ];

    public static double ToMetres(double feet) => Interpolate(feet, l => l.Feet, l => l.Metres, 0.3048);
    public static double ToFeet(double metres) => Interpolate(metres, l => l.Metres, l => l.Feet, 1 / 0.3048);

    /// <summary>沿高度层表走 steps 档；不在表上时第一步先到相邻的层。最低到 0，表顶以上每 600 米一档。</summary>
    public static double Step(double feet, int steps)
    {
        const double tolerance = 30;
        if (steps == 0) return feet;
        var top = Table[^1];
        for (; steps > 0 && feet >= top.Feet - tolerance; steps--) feet = ToFeet(top.Metres + (Math.Floor((ToMetres(feet) - top.Metres) / 600 + 0.02) + 1) * 600);
        for (; steps < 0 && feet > top.Feet + tolerance; steps++) feet = ToFeet(top.Metres + (Math.Ceiling((ToMetres(feet) - top.Metres) / 600 - 0.02) - 1) * 600);
        if (steps == 0) return feet;
        var index = steps > 0
            ? Table.TakeWhile(l => l.Feet <= feet + tolerance).Count() - 1 + steps
            : Table.TakeWhile(l => l.Feet < feet - tolerance).Count() + steps;
        return Table[Math.Clamp(index, 0, Table.Count - 1)].Feet;
    }

    private static double Interpolate(double value, Func<(int Metres, int Feet), int> from, Func<(int Metres, int Feet), int> to, double ratio)
    {
        if (value <= 0) return value * ratio;
        for (var i = 1; i < Table.Count; i++)
        {
            double a = from(Table[i - 1]), b = from(Table[i]);
            if (value <= b) return to(Table[i - 1]) + (value - a) / (b - a) * (to(Table[i]) - to(Table[i - 1]));
        }
        return to(Table[^1]) + (value - from(Table[^1])) * ratio;
    }
}
