using System.Globalization;

namespace AtcTrainer.Core.Nav;

/// <summary>EuroScope 坐标：N040.04.23.999 / E116.35.53.999，或十进制度。</summary>
public static class Coordinates
{
    public static bool TryParse(string lat, string lon, out LatLon position)
    {
        position = default;
        if (!TryAxis(lat.Trim(), 'N', 'S', 90, out var a) || !TryAxis(lon.Trim(), 'E', 'W', 180, out var b)) return false;
        position = new LatLon(a, b);
        return true;
    }

    public static string FormatLat(double lat) => Format(lat, 'N', 'S');
    public static string FormatLon(double lon) => Format(lon, 'E', 'W');

    private static bool TryAxis(string text, char positive, char negative, double limit, out double value)
    {
        value = 0;
        if (text.Length == 0) return false;
        var sign = 0;
        var c = char.ToUpperInvariant(text[0]);
        if (c == positive) sign = 1;
        else if (c == negative) sign = -1;
        if (sign == 0)
            return double.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value)
                   && Math.Abs(value) <= limit;

        var parts = text[1..].Split('.', 3);
        if (parts.Length < 3)
        {
            if (!TryNumber(text[1..], out value) || value > limit) return false;
            value *= sign;
            return true;
        }
        if (!TryNumber(parts[0], out var d) || !TryNumber(parts[1], out var m) || !TryNumber(parts[2], out var s) || m >= 60 || s >= 60) return false;
        value = d + m / 60 + s / 3600;
        if (value > limit) return false;
        value *= sign;
        return true;
    }

    private static bool TryNumber(string text, out double value) =>
        double.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value);

    private static string Format(double value, char positive, char negative)
    {
        // 先换成整数毫秒再拆，避免出现 60.000 秒
        var ms = (long)Math.Round(Math.Abs(value) * 3_600_000);
        return string.Create(CultureInfo.InvariantCulture,
            $"{(value < 0 ? negative : positive)}{ms / 3_600_000:000}.{ms / 60_000 % 60:00}.{ms / 1000 % 60:00}.{ms % 1000:000}");
    }
}
