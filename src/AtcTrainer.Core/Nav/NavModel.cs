namespace AtcTrainer.Core.Nav;

public enum NavKind { Fix, Vor, Ndb, Airport }

public sealed record NavPoint(string Name, LatLon Position, NavKind Kind)
{
    /// <summary>NavData 把航向台也列成 VOR，只能按频率认：108–111.95 且十分位是奇数。</summary>
    public bool IsLocalizer { get; init; }
}

/// <summary>一个跑道方向。Threshold 是着陆入口，End 是另一头。</summary>
public sealed record Runway(string Airport, string Id, LatLon Threshold, LatLon End)
{
    public double HeadingTrue => Geo.BearingTrue(Threshold, End);
    public double LengthNm => Geo.DistanceNm(Threshold, End);
}

public enum ProcedureKind { Sid, Star }

public sealed record Procedure(ProcedureKind Kind, string Airport, string Runway, string Name, IReadOnlyList<string> Points)
{
    /// <summary>带坐标和高度限制的点；.ese 里的程序只有点名，为空。</summary>
    public IReadOnlyList<RouteLeg> Legs { get; init; } = [];
}

/// <summary>航路上的一个点。</summary>
public sealed record RouteLeg(string Name, LatLon Position)
{
    public ProcedureAltitude? Altitude { get; init; }
}

/// <summary>程序的过点高度。Kind：+ 不低于，- 不高于，= 正好。</summary>
public readonly record struct ProcedureAltitude(double Feet, char Kind);

/// <summary>机场图上的文字：滑行道名、机位号。</summary>
public sealed record MapLabel(string Text, LatLon Position);

/// <summary>雷达底图的一段折线。Layer 是 .sct 段名（ARTCC、GEO、HIGH AIRWAY…）。</summary>
public sealed record MapLine(string Layer, LatLon From, LatLon To);
