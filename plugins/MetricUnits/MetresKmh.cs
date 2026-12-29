using System.Globalization;
using AtcTrainer.Core.Units;

namespace MetricUnits;

/// <summary>米 / 公里每小时。裸数字按米、公里每小时；写明 FT、FL、KT 时仍按英制。标牌：高度百米三位，速度十公里每小时三位。</summary>
public sealed class MetresKmh : IUnitSystem
{
    private const double KmhPerKnot = 1.852;

    public string Id => "m-kmh";
    public string Name => AtcTrainer.L.T("米 / 公里每小时");
    public string AltitudeUnit => "M";
    public string SpeedUnit => "KM/H";

    public string FormatAltitude(double feet) => ((long)Math.Round(MetricLevels.ToMetres(feet) / 10) * 10).ToString(CultureInfo.InvariantCulture);
    public string FormatSpeed(double knots) => ((long)Math.Round(knots * KmhPerKnot)).ToString(CultureInfo.InvariantCulture);
    public string FormatAltitudeTag(double feet) => Tag(MetricLevels.ToMetres(feet) / 100);
    public string FormatSpeedTag(double knots) => Tag(knots * KmhPerKnot / 10);

    private static string Tag(double value) =>
        Math.Max(0, Math.Round(value, MidpointRounding.AwayFromZero)).ToString("000", CultureInfo.InvariantCulture);

    public bool TryParseAltitude(string text, out double feet)
    {
        text = text.Trim().ToUpperInvariant();
        if (text.StartsWith("FL") || text.EndsWith("FT")) return FeetKnots.Instance.TryParseAltitude(text, out feet);
        feet = 0;
        double metres;
        if (text.Length == 5 && text[0] == 'S') // ICAO 写法，十米：S0840 = 8400 米
        {
            if (!UnitText.TryNumber(text[1..], out metres)) return false;
            metres *= 10;
        }
        else if (!UnitText.TryNumber(text.EndsWith('M') ? text[..^1] : text, out metres)) return false;
        feet = MetricLevels.ToFeet(metres);
        return feet <= 60000;
    }

    public bool TryParseSpeed(string text, out double knots)
    {
        text = text.Trim().ToUpperInvariant();
        if (text.EndsWith("KT") || text.EndsWith("KTS")) return FeetKnots.Instance.TryParseSpeed(text, out knots);
        if (text.EndsWith("KM/H")) text = text[..^4];
        else if (text.EndsWith("KMH")) text = text[..^3];
        knots = UnitText.TryNumber(text, out var kmh) ? kmh / KmhPerKnot : 0;
        return knots is > 0 and <= 700;
    }

    public double StepAltitude(double feet, int steps) => MetricLevels.Step(feet, steps);
    public double StepSpeed(double knots, int steps) => Math.Max(0, UnitText.Step(knots * KmhPerKnot, 20, steps) / KmhPerKnot);
}
