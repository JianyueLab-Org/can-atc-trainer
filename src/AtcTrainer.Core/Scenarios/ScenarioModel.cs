using AtcTrainer.Core.Nav;
using AtcTrainer.Core.Sim;

namespace AtcTrainer.Core.Scenarios;

/// <summary>EuroScope PERFLINE 的一行。0 表示该高度不用这个值（马赫 / 表速二选一）。马赫是小数：文件里的 078 存成 0.78。</summary>
public sealed record PerformanceRow(int FlightLevel, double ClimbIas, double CruiseIas, double DescentIas,
    double ClimbMach, double CruiseMach, double DescentMach, double ClimbFpm, double DescentFpm);

public sealed record PerformanceTable(string Type, IReadOnlyList<PerformanceRow> Rows);

public sealed record ScenarioController(string Callsign, string Frequency);

/// <summary>剧本里的一架机。航路保持原文，由引擎载入时用导航数据解析。</summary>
public sealed record ScenarioAircraft
{
    public required string Callsign { get; init; }
    public string Type { get; init; } = "";
    public string Squawk { get; init; } = "2000";
    public TransponderMode Transponder { get; init; } = TransponderMode.ModeC;
    public LatLon Position { get; init; }
    public double AltitudeFt { get; init; }
    public double SpeedKt { get; init; }
    public double HeadingTrue { get; init; }
    public FlightPlan? Plan { get; init; }
    /// <summary>$ROUTE 原文，如 “DUGEB AA444 … ZBAA ILS36L”。</summary>
    public string Route { get; init; } = "";
    /// <summary>START，单位分钟。</summary>
    public double StartMinutes { get; init; }
    public double DelayMin { get; init; }
    public double DelayMax { get; init; }
    /// <summary>REQALT 的高度；没有为 null。</summary>
    public double? RequestedAltitudeFt { get; init; }
    public string InitialPseudoPilot { get; init; } = "";
    /// <summary>SIMDATA、IASVARIATION 等本程序不解释的原行，保存时原样写回。</summary>
    public IReadOnlyList<string> ExtraLines { get; init; } = [];
}

public sealed record Scenario
{
    public string Name { get; init; } = "";
    public double AirportElevationFt { get; init; }
    /// <summary>ILS 行定义的跑道；Airport 在格式里没有，能从目的地推断就填，否则为空串。</summary>
    public IReadOnlyList<Runway> Runways { get; init; } = [];
    public IReadOnlyList<ScenarioController> Controllers { get; init; } = [];
    public IReadOnlyList<PerformanceTable> Performance { get; init; } = [];
    public IReadOnlyList<ScenarioAircraft> Aircraft { get; init; } = [];
    /// <summary>文件头里本程序不解释的原行（含注释），保存时写回。</summary>
    public IReadOnlyList<string> HeaderExtraLines { get; init; } = [];
    /// <summary>解析时跳过的行（带行号和原因），界面要告诉用户。</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}
