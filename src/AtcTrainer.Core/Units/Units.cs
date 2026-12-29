namespace AtcTrainer.Core.Units;

/// <summary>
/// 单位制：只影响显示和输入，内部永远是英尺和节。主程序只自带 <see cref="FeetKnots"/>，
/// 其他单位制由插件通过 <see cref="Plugins.IPluginHost.AddUnitSystem"/> 加入。
/// </summary>
public interface IUnitSystem
{
    /// <summary>稳定的标识，存在设置里。</summary>
    string Id { get; }
    string Name { get; }
    /// <summary>短标签，如 FT、KT、M、KMH。</summary>
    string AltitudeUnit { get; }
    string SpeedUnit { get; }
    string FormatAltitude(double feet);
    string FormatSpeed(double knots);
    /// <summary>标牌用的紧凑高度，如 177（百英尺）。</summary>
    string FormatAltitudeTag(double feet);
    string FormatSpeedTag(double knots);
    /// <summary>解析用户输入（可带单位后缀）。</summary>
    bool TryParseAltitude(string text, out double feet);
    bool TryParseSpeed(string text, out double knots);
    /// <summary>面板上“加一档 / 减一档”：返回相邻的整档高度（英尺）。</summary>
    double StepAltitude(double feet, int steps);
    double StepSpeed(double knots, int steps);
}

/// <summary>默认单位制：英尺、节。3 位以内的高度按飞行高度层（百英尺）理解：120 → 12000，FL177 → 17700。</summary>
public sealed class FeetKnots : IUnitSystem
{
    public static readonly FeetKnots Instance = new();
    public string Id => "ft-kt";
    public string Name => L.T("英尺 / 节");
    public string AltitudeUnit => "FT";
    public string SpeedUnit => "KT";
    public string FormatAltitude(double feet) => ((long)Math.Round(feet / 10) * 10).ToString();
    public string FormatSpeed(double knots) => Math.Round(knots).ToString("0");
    public string FormatAltitudeTag(double feet) => Math.Max(0, Math.Round(feet / 100)).ToString("000");
    public string FormatSpeedTag(double knots) => Math.Round(knots).ToString("000");

    public bool TryParseAltitude(string text, out double feet)
    {
        text = text.Trim().ToUpperInvariant();
        var level = text.StartsWith("FL");
        if (level) text = text[2..];
        var exact = !level && text.EndsWith("FT"); // 写明 FT 就按字面：900FT 是 900 英尺
        if (exact) text = text[..^2];
        if (!UnitText.TryNumber(text, out feet) || feet < 0) return false;
        if (level || (!exact && text.Length <= 3)) feet *= 100;
        return true;
    }

    public bool TryParseSpeed(string text, out double knots)
    {
        text = text.Trim().ToUpperInvariant();
        if (text.EndsWith("KTS")) text = text[..^3];
        else if (text.EndsWith("KT")) text = text[..^2];
        return UnitText.TryNumber(text, out knots) && knots > 0;
    }

    public double StepAltitude(double feet, int steps) => Math.Max(0, UnitText.Step(feet, 1000, steps));
    public double StepSpeed(double knots, int steps) => Math.Max(0, UnitText.Step(knots, 10, steps));
}

public static class UnitText
{
    /// <summary>高度和速度不设上下限，由教员决定；只挡住十位以上的数，免得换算和发包时溢出。</summary>
    public static bool TryNumber(string text, out double value) =>
        double.TryParse(text.Trim(), System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out value) && value < 1e9;

    /// <summary>不在整档上时先对齐到相邻整档。</summary>
    public static double Step(double value, double size, int steps)
    {
        var n = value / size;
        var aligned = Math.Abs(n - Math.Round(n)) < 0.02;
        var start = aligned ? Math.Round(n) : steps > 0 ? Math.Floor(n) : Math.Ceiling(n);
        return (start + steps) * size;
    }
}
