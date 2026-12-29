using AtcTrainer.Core.Nav;

namespace AtcTrainer.Core.Sim;

internal enum PatternLeg { Entry, Upwind, Crosswind, Downwind, Base, Final }

internal enum LandingOption { FullStop, TouchAndGo, StopAndGo, LowApproach }

/// <summary>起落航线。五边本身借用进近模式飞，所以 Leg == Final 时 Lateral 是 Approach。</summary>
internal sealed class PatternState
{
    public required Runway Runway { get; init; }
    public required bool Left { get; set; }
    /// <summary>下一圈的方向（MLT / MRT）。</summary>
    public bool NextLeft { get; set; }
    public PatternLeg Leg { get; set; }
    /// <summary>Entry 时：飞到加入点后从哪一边开始。</summary>
    public PatternLeg EntryLeg { get; set; }
    public double? SizeNm { get; set; }
    public LandingOption Option { get; set; }
    /// <summary>停下后几秒再滑跑；null = 等 GO。</summary>
    public double? StopSeconds { get; set; }
    public double StoppedSeconds { get; set; }
    public bool Extend { get; set; }
    public bool TurnNow { get; set; }
    public bool Short { get; set; }
    public bool Make270 { get; set; }
    /// <summary>左航线 -1，右航线 1。</summary>
    public int Sign => Left ? -1 : 1;
}

public sealed partial class SimEngine
{
    private double PatternAltitude(Pilot p) => RoundUp(Scenario.AirportElevationFt + (p.Perf.ApproachIas < 100 ? 1000 : 1500));

    /// <summary>三边离跑道的距离；不会小于这种飞机转得过来的宽度。</summary>
    internal static double PatternSize(Pilot p)
    {
        var speed = p.Perf.ApproachIas * 1.25;
        var radius = TurnRadius(speed, Math.Min(3, 1091 * Math.Tan(MaxBank * Rad) / speed));
        return p.Pattern?.SizeNm is { } size ? Math.Max(size, radius * 2.1) : Math.Max(1, radius * 2.4);
    }

    internal void EnterPattern(Aircraft ac, Runway runway, bool left, PatternLeg leg)
    {
        var p = _pilots[ac];
        var old = p.Pattern;
        EnterLateral(ac, LateralMode.Pattern);
        p.RouteRunway = null;
        p.RouteRunwayId = null;
        p.Pattern = new PatternState
        {
            Runway = runway, Left = left, NextLeft = left, Leg = PatternLeg.Entry, EntryLeg = leg,
            SizeNm = old?.SizeNm, Option = old?.Option ?? LandingOption.FullStop, StopSeconds = old?.StopSeconds
        };
        ac.AssignedAltitudeFt = leg == PatternLeg.Final
            ? Math.Min(ac.AltitudeFt, Math.Round(GlidePath(FinalEntryNm(p)) / 100) * 100)
            : PatternAltitude(p);
        ac.AssignedVsFpm = null;
    }

    /// <summary>五边长度：比航线宽度多留半个转弯，好在入口前对正。</summary>
    private static double FinalNm(Pilot p) => PatternSize(p) * 1.4;

    private static double FinalEntryNm(Pilot p) => Math.Max(3, PatternSize(p) * 2);

    /// <summary>从跑道上空或离地后开始新的一圈。</summary>
    private void StartLap(Aircraft ac, Pilot p)
    {
        var pattern = p.Pattern!;
        EnterLateral(ac, LateralMode.Pattern);
        p.RouteRunway = null;
        p.RouteRunwayId = null;
        p.Pattern = pattern;
        pattern.Left = pattern.NextLeft;
        pattern.StoppedSeconds = 0;
        BeginLeg(pattern, PatternLeg.Upwind);
        ac.AssignedAltitudeFt = PatternAltitude(p);
        ac.AssignedIasKt = ac.AssignedMach = ac.AssignedVsFpm = null;
    }

    private static void BeginLeg(PatternState pattern, PatternLeg leg)
    {
        pattern.Leg = leg;
        pattern.Extend = pattern.TurnNow = false;
    }

    /// <summary>跑道坐标系里的点：along 沿落地方向，side 朝航线一侧。</summary>
    private static LatLon PatternPoint(PatternState s, double along, double side)
    {
        var course = s.Runway.HeadingTrue;
        return Geo.Destination(Geo.Destination(s.Runway.Threshold, course, along), course + 90 * s.Sign, side);
    }

    private double FlyPattern(Aircraft ac, Pilot p, double tas, double maxRate)
    {
        var s = p.Pattern!;
        var course = s.Runway.HeadingTrue;
        var size = PatternSize(p);
        var final = FinalNm(p);
        var along = Geo.AlongTrackNm(s.Runway.Threshold, course, ac.Position);
        var side = Geo.CrossTrackNm(s.Runway.Threshold, course, ac.Position) * s.Sign;
        var lead = TurnRadius(ac.GroundSpeedKt, maxRate) + ac.GroundSpeedKt / 3600 * 3;
        var length = s.Runway.LengthNm;
        // 270 度转弯还没转完时不判断下一边
        var turning = p.TurnRemaining != 0;

        switch (s.Leg)
        {
            case PatternLeg.Entry:
                var (at, next) = s.EntryLeg switch
                {
                    PatternLeg.Crosswind => (PatternPoint(s, length + 0.5, 0), PatternPoint(s, length + 0.5, size)),
                    PatternLeg.Downwind => (PatternPoint(s, length / 2, size), PatternPoint(s, -final, size)),
                    PatternLeg.Base => (PatternPoint(s, -final, size), PatternPoint(s, -final, 0)),
                    _ => (PatternPoint(s, -FinalEntryNm(p), 0), s.Runway.Threshold)
                };
                if (!Reached(ac, at, next, maxRate)) return Steer(Geo.BearingTrue(ac.Position, at), tas);
                if (s.EntryLeg == PatternLeg.Final) return ToFinal(ac, p);
                BeginLeg(s, s.EntryLeg);
                break;
            case PatternLeg.Upwind:
                if (!turning && (s.TurnNow || (!s.Extend && along > length + 0.2 && ac.AltitudeFt > PatternAltitude(p) - 300)))
                    NextLeg(PatternLeg.Crosswind, course + 90 * s.Sign);
                break;
            case PatternLeg.Crosswind:
                if (!turning && (s.TurnNow || (!s.Extend && side >= size - lead))) NextLeg(PatternLeg.Downwind, course + 180);
                break;
            case PatternLeg.Downwind:
                if (!turning && (s.TurnNow || (!s.Extend && along <= lead - (s.Short ? final / 2 : final)))) NextLeg(PatternLeg.Base, course - 90 * s.Sign);
                break;
            case PatternLeg.Base:
                ac.AssignedAltitudeFt = Math.Max(Scenario.AirportElevationFt + 300,
                    Math.Min(ac.AssignedAltitudeFt, GlidePath(Math.Max(0, side) + Math.Max(0, -along))));
                if (!turning && side <= lead) return ToFinal(ac, p);
                break;
        }

        return s.Leg switch
        {
            PatternLeg.Crosswind => Steer(course + 90 * s.Sign, tas),
            PatternLeg.Downwind => Track(PatternPoint(s, 0, size), course + 180),
            PatternLeg.Base => Steer(course - 90 * s.Sign, tas),
            _ => Track(s.Runway.Threshold, course)
        };

        double Track(LatLon origin, double track) =>
            Steer(track - Math.Clamp(Geo.CrossTrackNm(origin, track, ac.Position) * 60, -30, 30), tas);

        void NextLeg(PatternLeg leg, double heading)
        {
            BeginLeg(s, leg);
            Turn270(ac, p, Steer(heading, tas));
        }
    }

    /// <summary>设了 M270 时，这个转弯改从反方向转 270 度。</summary>
    private static void Turn270(Aircraft ac, Pilot p, double heading)
    {
        if (!p.Pattern!.Make270) return;
        p.Pattern.Make270 = false;
        StartTurn(ac, p, heading, p.Pattern.Left ? TurnDirection.Right : TurnDirection.Left);
    }

    private double ToFinal(Aircraft ac, Pilot p)
    {
        var s = p.Pattern!;
        BeginLeg(s, PatternLeg.Final);
        ac.Lateral = LateralMode.Approach;
        ac.Phase = FlightPhase.Approach;
        ac.AssignedRunway = s.Runway;
        ac.LocalizerCaptured = ac.GlideslopeCaptured = true;
        ac.AssignedVsFpm = null;
        ac.Expedite = false;
        Turn270(ac, p, s.Runway.HeadingTrue);
        return s.Runway.HeadingTrue;
    }

    /// <summary>给已经在进近的飞机加上落地方式。</summary>
    internal PatternState? PatternOf(Aircraft ac)
    {
        var p = _pilots[ac];
        if (p.Pattern is null && ac is { Lateral: LateralMode.Approach, AssignedRunway: { } runway })
            p.Pattern = new PatternState { Runway = runway, Left = true, NextLeft = true, Leg = PatternLeg.Final };
        return p.Pattern;
    }

    /// <summary>接地后马上再起飞，或停够时间后再起飞。</summary>
    internal void RollAgain(Aircraft ac, Pilot p)
    {
        CancelApproach(ac);
        p.DepartureRunway = p.Pattern!.Runway;
        BeginRoll(ac, p);
    }

    private static string PatternStatus(PatternState s) => s.Leg switch
    {
        PatternLeg.Entry => L.F($"加入{(s.EntryLeg == PatternLeg.Final ? "" : s.Left ? L.T("左") : L.T("右"))}{LegName(s.EntryLeg)} {s.Runway.Id}"),
        _ => $"{(s.Left ? L.T("左") : L.T("右"))}{LegName(s.Leg)} {s.Runway.Id}{(s.Extend ? L.T("（延长）") : "")}"
    } + OptionText(s);

    private static string LegName(PatternLeg leg) => leg switch
    {
        PatternLeg.Upwind => L.T("一边"), PatternLeg.Crosswind => L.T("二边"), PatternLeg.Downwind => L.T("三边"), PatternLeg.Base => L.T("四边"), _ => L.T("五边")
    };

    private static string OptionText(PatternState? s) => s?.Option switch
    {
        LandingOption.TouchAndGo => L.T(" · 连续起落"), LandingOption.StopAndGo => L.T(" · 停止再起飞"), LandingOption.LowApproach => L.T(" · 低空通场"), _ => ""
    };
}
