namespace AtcTrainer.Core;

public readonly record struct LatLon(double Lat, double Lon);

/// <summary>球面计算。距离用海里，角度用度；方位都是真方位，磁差由调用方处理。</summary>
public static class Geo
{
    public const double EarthRadiusNm = 3440.065;
    private const double Rad = Math.PI / 180;

    public static double DistanceNm(LatLon a, LatLon b)
    {
        double dLat = (b.Lat - a.Lat) * Rad, dLon = (b.Lon - a.Lon) * Rad;
        var h = Math.Pow(Math.Sin(dLat / 2), 2) + Math.Cos(a.Lat * Rad) * Math.Cos(b.Lat * Rad) * Math.Pow(Math.Sin(dLon / 2), 2);
        return 2 * EarthRadiusNm * Math.Asin(Math.Min(1, Math.Sqrt(h)));
    }

    public static double BearingTrue(LatLon a, LatLon b)
    {
        double lat1 = a.Lat * Rad, lat2 = b.Lat * Rad, dLon = (b.Lon - a.Lon) * Rad;
        var y = Math.Sin(dLon) * Math.Cos(lat2);
        var x = Math.Cos(lat1) * Math.Sin(lat2) - Math.Sin(lat1) * Math.Cos(lat2) * Math.Cos(dLon);
        return Normalize360(Math.Atan2(y, x) / Rad);
    }

    public static LatLon Destination(LatLon from, double bearingTrue, double distanceNm)
    {
        double d = distanceNm / EarthRadiusNm, b = bearingTrue * Rad, lat1 = from.Lat * Rad, lon1 = from.Lon * Rad;
        var lat2 = Math.Asin(Math.Sin(lat1) * Math.Cos(d) + Math.Cos(lat1) * Math.Sin(d) * Math.Cos(b));
        var lon2 = lon1 + Math.Atan2(Math.Sin(b) * Math.Sin(d) * Math.Cos(lat1), Math.Cos(d) - Math.Sin(lat1) * Math.Sin(lat2));
        return new LatLon(lat2 / Rad, (lon2 / Rad + 540) % 360 - 180);
    }

    /// <summary>点到航线（从 origin 沿 courseTrue）的横向偏差，右侧为正。</summary>
    public static double CrossTrackNm(LatLon origin, double courseTrue, LatLon point)
    {
        var d = DistanceNm(origin, point) / EarthRadiusNm;
        return Math.Asin(Math.Sin(d) * Math.Sin((BearingTrue(origin, point) - courseTrue) * Rad)) * EarthRadiusNm;
    }

    /// <summary>沿航线方向的投影距离，前方为正。</summary>
    public static double AlongTrackNm(LatLon origin, double courseTrue, LatLon point) =>
        DistanceNm(origin, point) * Math.Cos((BearingTrue(origin, point) - courseTrue) * Rad);

    public static double Normalize360(double deg) { deg %= 360; return deg < 0 ? deg + 360 : deg; }

    /// <summary>从 from 转到 to 的最短角度，右转为正，范围 (-180, 180]。</summary>
    public static double TurnDelta(double from, double to) { var d = Normalize360(to - from); return d > 180 ? d - 360 : d; }
}
