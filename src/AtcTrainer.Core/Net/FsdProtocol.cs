using System.Globalization;
using System.Text;
using AtcTrainer.Core.Sim;

namespace AtcTrainer.Core.Net;

/// <summary>某一刻的航空器状态，从界面线程复制出来给连接线程用。</summary>
internal sealed record AircraftSnapshot(string Callsign, string Type, string Squawk, TransponderMode Transponder, FlightPlan Plan,
    LatLon Position, double AltitudeFt, double AglFt, double Pitch, double Bank, double Heading, int GroundSpeed, bool OnGround, bool GearDown)
{
    // 按真实时间算出来的速度（米每秒、度每秒），所以倍速和暂停在别人那里也是对的
    public double East { get; init; }
    public double Up { get; init; }
    public double North { get; init; }
    public double HeadingRate { get; init; }

    public bool Stopped
    {
        get
        {
            const double tolerance = 0.005;
            return Math.Abs(East) < tolerance && Math.Abs(Up) < tolerance && Math.Abs(North) < tolerance
                && Math.Abs(HeadingRate * Math.PI / 180) < tolerance;
        }
    }
}

/// <summary>FSD 包的拼装和拆解，与 can-pilot-client 的 FsdProtocol 相同（对照 can-fsd 的 docs/protocol.md）。</summary>
internal static class FsdProtocol
{
    public const int ProtocolRevision = 101;
    public const string ClientId = "0001";
    public const string ClientName = "CAN ATC Trainer";
    public const int SimulatorMsfs2020 = 10;
    public const string RangedAll = "@94836";
    private const int MaxCallsignLength = 12;

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
    private static readonly Encoding LegacyChinese = CreateLegacyEncoding();

    private static Encoding CreateLegacyEncoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(54936);
    }

    /// <summary>优先 UTF-8；兼容旧管制端的 GB18030。</summary>
    public static string Decode(ReadOnlySpan<byte> bytes)
    {
        try { return StrictUtf8.GetString(bytes); }
        catch (DecoderFallbackException) { return LegacyChinese.GetString(bytes); }
    }

    /// <summary>冒号和换行会破坏分帧。</summary>
    public static string Sanitize(string? text) =>
        (text ?? "").Replace(':', ' ').Replace('\r', ' ').Replace('\n', ' ').Trim();

    public static string? CallsignProblem(string callsign)
    {
        if (callsign.Length is < 2 or > MaxCallsignLength)
            return L.F($"呼号 {callsign} 有 {callsign.Length} 个字符，服务器要求 2 到 {MaxCallsignLength} 个。");
        return callsign.Any(c => !(c is >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '-'))
            ? L.F($"呼号 {callsign} 只能包含字母、数字、下划线和连字符。") : null;
    }

    /// <summary>不带第 9 段 challenge，服务端就不会发起客户端质询。</summary>
    public static string Ident(string callsign, string cid) =>
        $"$ID{callsign}:SERVER:{ClientId}:{ClientName}:1:0:{cid}:{callsign.Sum(c => (int)c) * 7919}";

    public static string AddPilot(string callsign, string cid, string password, int rating, string realName) =>
        $"#AP{callsign}:SERVER:{cid}:{password}:{rating}:{ProtocolRevision}:{SimulatorMsfs2020}:{realName}";

    public static uint PackPbh(double pitch, double bank, double heading, bool onGround)
    {
        static uint Quantise(double value) =>
            (uint)(long)Math.Round(Geo.Normalize360(value) * 1024.0 / 360.0, MidpointRounding.ToEven) & 0x3FF;
        return (Quantise(pitch) << 22) | (Quantise(bank) << 12) | (Quantise(heading) << 2) | (onGround ? 2u : 0u);
    }

    public static string Position(AircraftSnapshot s, int rating)
    {
        var mode = s.Transponder switch { TransponderMode.Ident => 'Y', TransponderMode.ModeC => 'N', _ => 'S' };
        var squawk = s.Squawk.Length == 4 && s.Squawk.All(c => c is >= '0' and <= '7') ? s.Squawk : "2000";
        return string.Create(Inv, $"@{mode}:{s.Callsign}:{squawk}:{rating}:{s.Position.Lat:F5}:{s.Position.Lon:F5}:{(int)Math.Round(s.AltitudeFt)}:{s.GroundSpeed}:{PackPbh(s.Pitch, s.Bank, s.Heading, s.OnGround)}:0");
    }

    /// <summary>`^` / `#SL` 13 段，`#ST` 7 段。</summary>
    public static string FastPosition(string kind, AircraftSnapshot s)
    {
        var head = string.Create(Inv, $"{kind}{s.Callsign}:{s.Position.Lat:F6}:{s.Position.Lon:F6}:{s.AltitudeFt:F2}:{s.AglFt:F2}:{PackPbh(s.Pitch, s.Bank, s.Heading, s.OnGround)}");
        return kind == "#ST" ? head + ":0.00"
            : string.Create(Inv, $"{head}:{s.East:F4}:{s.Up:F4}:{s.North:F4}:0.0000:{s.HeadingRate * Math.PI / 180:F4}:0.0000:0.00");
    }

    /// <summary>一共 17 段，少一段整包被拒。</summary>
    public static string FlightPlan(AircraftSnapshot s)
    {
        static string Or(string value, string fallback) => value.Length > 0 ? value : fallback;
        var p = s.Plan;
        var rules = Sanitize(p.Rules);
        return $"$FP{s.Callsign}:SERVER:" + string.Join(':',
            rules.Length > 0 ? rules[..1] : "I", Or(Sanitize(p.AircraftType), Sanitize(s.Type)), Sanitize(p.CruiseSpeed),
            Sanitize(p.Departure).ToUpperInvariant(), Sanitize(p.DepartureTime), Sanitize(p.ActualTime), Sanitize(p.CruiseAltitude),
            Sanitize(p.Destination).ToUpperInvariant(), Or(Sanitize(p.EnrouteHours), "0"), Or(Sanitize(p.EnrouteMinutes), "0"),
            Or(Sanitize(p.FuelHours), "0"), Or(Sanitize(p.FuelMinutes), "0"), Sanitize(p.Alternate).ToUpperInvariant(),
            Sanitize(p.Remarks), Sanitize(p.Route).ToUpperInvariant());
    }
}
