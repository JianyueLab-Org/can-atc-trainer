using AtcTrainer.Core.Commands;
using AtcTrainer.Core.Nav;
using AtcTrainer.Core.Scenarios;
using AtcTrainer.Core.Units;

namespace AtcTrainer.Core.Sim;

internal enum HoldPhase { ToFix, Outbound, Inbound }

internal sealed class HoldState
{
    public required RouteLeg Fix { get; init; }
    public required bool Left { get; init; }
    public double InboundTrue { get; set; }
    public HoldPhase Phase { get; set; }
    public double OutboundSeconds { get; set; }
    /// <summary>指定了入航航迹时不按到点方向定。</summary>
    public bool FixedCourse { get; init; }
    /// <summary>出航边长；null 按时间。</summary>
    public double? LegNm { get; init; }
}

internal sealed record QueuedCommand(TimeSpan Due, string Slot, int Batch, string Text, Command Command, IReadOnlyList<string> Args, string RawArgs, IUnitSystem Units);

/// <summary>航路原文里的一个词；没解析出来时 Leg 为 null，换导航数据后再试。</summary>
internal sealed class RouteToken(string name, RouteLeg? leg)
{
    public string Name { get; } = name;
    public RouteLeg? Leg { get; set; } = leg;
}

/// <summary>引擎内部状态：机组的“脑子”，不对外公开。</summary>
internal sealed class Pilot
{
    public required ScenarioAircraft Source { get; init; }
    public required Performance Perf { get; set; }
    public List<QueuedCommand> Queue { get; } = [];
    public List<Trigger> Triggers { get; } = [];
    public List<Crossing> Crossings { get; } = [];
    /// <summary>上一步刚飞过的航路点，给触发指令用。</summary>
    public List<RouteLeg> Passed { get; } = [];
    public List<RouteToken> Tokens { get; } = [];
    /// <summary>航路末尾的 ILSxx；飞到最后一段时自动进近。</summary>
    public string? RouteRunwayId { get; set; }
    public Runway? RouteRunway { get; set; }
    /// <summary>没有别的目标时保持的航向（真）。</summary>
    public double HoldHeadingTrue { get; set; }
    /// <summary>指定了左 / 右转时还剩多少度（有符号）；0 = 走最短方向。</summary>
    public double TurnRemaining { get; set; }
    public HoldState? Hold { get; set; }
    public bool OrbitLeft { get; set; }
    public TimeSpan? IdentUntil { get; set; }
    public bool RouteEndReported { get; set; }
    public bool TooHighReported { get; set; }
    /// <summary>没有速度指令时保持的表速：剧本给的初速，之后只减不增。爬升或 NS 后清空，改按性能表。</summary>
    public double? CarriedIas { get; set; }
    /// <summary>自动下高时比计划高：允许下得比 3 度陡一些来追。</summary>
    public bool AboveProfile { get; set; }
    /// <summary>自动下高写进指令高度的值；指令高度已不是它，说明被别的指令改了。</summary>
    public double? AutoTargetFt { get; set; }
    /// <summary>按程序上升（CVIA）：过完最后一个限制点后继续上升到这里。</summary>
    public double? ClimbViaFt { get; set; }
    public PatternState? Pattern { get; set; }
    /// <summary>只许可加入航向道（JFAC），不下滑。</summary>
    public bool LocalizerOnly { get; set; }
    /// <summary>到最后 4.5 海里时已取消过原来的速度指令；之后再指定的照飞。</summary>
    public bool FinalSpeed { get; set; }
    /// <summary>还要转多少度的 360 度盘旋。</summary>
    public double CircleRemaining { get; set; }
    /// <summary>五边 S 弯还剩几个半弯，和当前偏向（右为 1）。</summary>
    public int STurns { get; set; }
    public int STurnSign { get; set; }

    // 地面
    /// <summary>剧本里就停在地面，入场后是 Parked。</summary>
    public bool StartsOnGround { get; init; }
    public List<LatLon> TaxiPath { get; } = [];
    public bool TaxiHeld { get; set; }
    /// <summary>滑行终点是哪条跑道（在外面等）。</summary>
    public Runway? TaxiRunway { get; set; }
    public List<Runway> HoldShort { get; } = [];
    public Runway? HoldingShort { get; set; }
    /// <summary>只进跑道等待，不起飞。</summary>
    public bool LineUp { get; set; }
    public Aircraft? GiveWayTo { get; set; }
    public double GiveWayNm { get; set; }
    public double PushRemainingNm { get; set; }
    public Runway? DepartureRunway { get; set; }
    /// <summary>离地后开始执行航向 / 航路的高度。</summary>
    public double? TurnAltitudeFt { get; set; }
    public double VacatedSeconds { get; set; } = -1;
}
