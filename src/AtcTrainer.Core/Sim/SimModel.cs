using AtcTrainer.Core.Nav;

namespace AtcTrainer.Core.Sim;

/// <summary>Pending = 还没到入场时间；其余为在场状态。</summary>
public enum FlightPhase { Pending, Parked, Taxi, Takeoff, Airborne, Approach, Rollout }

/// <summary>Heading = 按指定航向；Route = 沿航路；Approach = 进近（截获前保持原航向 / 航路）；Hold = 等待；Orbit = 盘旋；Pattern = 起落航线（五边除外）。</summary>
public enum LateralMode { Heading, Route, Approach, Hold, Orbit, Pattern }

public enum TurnDirection { Shortest, Left, Right }

public enum TransponderMode { Standby, ModeC, Ident }

public sealed record FlightPlan
{
    public string Rules { get; init; } = "I";
    public string AircraftType { get; init; } = "";
    public string CruiseSpeed { get; init; } = "";
    public string Departure { get; init; } = "";
    public string DepartureTime { get; init; } = "";
    public string ActualTime { get; init; } = "";
    public string CruiseAltitude { get; init; } = "";
    public string Destination { get; init; } = "";
    public string EnrouteHours { get; init; } = "0";
    public string EnrouteMinutes { get; init; } = "0";
    public string FuelHours { get; init; } = "0";
    public string FuelMinutes { get; init; } = "0";
    public string Alternate { get; init; } = "";
    public string Remarks { get; init; } = "";
    public string Route { get; init; } = "";
}

/// <summary>一架航空器的全部状态。只由 SimEngine 在界面线程上修改；其他代码只读。</summary>
public sealed class Aircraft
{
    public required string Callsign { get; init; }
    public string Type { get; set; } = "A320";
    public FlightPlan Plan { get; set; } = new();
    public string Squawk { get; set; } = "2000";
    public TransponderMode Transponder { get; set; } = TransponderMode.ModeC;

    public FlightPhase Phase { get; set; } = FlightPhase.Airborne;
    /// <summary>入场时刻（仿真时间）。</summary>
    public TimeSpan SpawnAt { get; set; }

    // —— 当前状态 ——
    public LatLon Position { get; set; }
    public double AltitudeFt { get; set; }
    public double HeadingTrue { get; set; }
    public double BankDeg { get; set; }
    public double PitchDeg { get; set; }
    public double IasKt { get; set; }
    public double GroundSpeedKt { get; set; }
    /// <summary>航迹方向（真），有风时与航向不同。</summary>
    public double TrackTrue { get; set; }
    public double VerticalSpeedFpm { get; set; }
    public bool OnGround => Phase is FlightPhase.Parked or FlightPhase.Taxi or FlightPhase.Takeoff or FlightPhase.Rollout;

    // —— 指令目标 ——
    public LateralMode Lateral { get; set; } = LateralMode.Route;
    /// <summary>指定航向（磁）；沿航路飞时为 null。</summary>
    public double? AssignedHeadingMag { get; set; }
    public TurnDirection Turn { get; set; }
    public double AssignedAltitudeFt { get; set; }
    /// <summary>null = 按性能表自动。</summary>
    public double? AssignedIasKt { get; set; }
    public double? AssignedMach { get; set; }
    public double? AssignedVsFpm { get; set; }
    public bool Expedite { get; set; }
    /// <summary>自动下高（AD）：机组自己选下降点，最低下到这个高度；null = 没有打开。</summary>
    public double? AutoDescendFt { get; set; }
    /// <summary>自动减速（AS）：没有速度指令时按到跑道的距离减速。</summary>
    public bool AutoSpeed { get; set; }

    public List<RouteLeg> Route { get; set; } = [];
    /// <summary>Route 里正在飞往的点；等于 Route.Count 表示航路飞完。</summary>
    public int RouteIndex { get; set; }
    public Runway? AssignedRunway { get; set; }
    public bool LocalizerCaptured { get; set; }
    public bool GlideslopeCaptured { get; set; }

    /// <summary>飞行员反应延迟范围（秒），来自剧本 DELAY。</summary>
    public (double Min, double Max) ReactionDelay { get; set; }
    /// <summary>已下达、机组还没开始执行的指令数。</summary>
    public int PendingCommands { get; set; }

    /// <summary>给教员看的一行现状，如 “直飞 AA443”“ILS36L 已截获”。由引擎维护。</summary>
    public string Status { get; set; } = "";
    /// <summary>给插件存自己的数据。</summary>
    public Dictionary<string, object> Tags { get; } = new(StringComparer.Ordinal);
}
