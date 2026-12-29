using AtcTrainer.Core.Units;

namespace MetricUnits;

/// <summary>高度和速度各用一个单位制；写明单位的输入始终按所写单位理解。</summary>
public sealed class MixedUnits(string id, string name, IUnitSystem altitude, IUnitSystem speed) : IUnitSystem
{
    /// <summary>主程序的 FeetKnots 不认公制后缀，写明公制的输入交给它。</summary>
    private static readonly MetresKmh Metric = new();

    public string Id => id;
    public string Name => AtcTrainer.L.T(name);
    public string AltitudeUnit => altitude.AltitudeUnit;
    public string SpeedUnit => speed.SpeedUnit;

    public string FormatAltitude(double feet) => altitude.FormatAltitude(feet);
    public string FormatSpeed(double knots) => speed.FormatSpeed(knots);
    public string FormatAltitudeTag(double feet) => altitude.FormatAltitudeTag(feet);
    public string FormatSpeedTag(double knots) => speed.FormatSpeedTag(knots);

    public bool TryParseAltitude(string text, out double feet)
    {
        text = text.Trim().ToUpperInvariant();
        var metric = text.EndsWith('M') || text.StartsWith('S'); // S0840 是 ICAO 公制写法
        return (metric ? Metric : altitude).TryParseAltitude(text, out feet);
    }

    public bool TryParseSpeed(string text, out double knots)
    {
        text = text.Trim().ToUpperInvariant();
        var metric = text.EndsWith("KM/H") || text.EndsWith("KMH");
        return (metric ? Metric : speed).TryParseSpeed(text, out knots);
    }

    public double StepAltitude(double feet, int steps) => altitude.StepAltitude(feet, steps);
    public double StepSpeed(double knots, int steps) => speed.StepSpeed(knots, steps);
}
