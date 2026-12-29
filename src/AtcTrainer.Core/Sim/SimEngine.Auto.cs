using AtcTrainer.Core.Nav;

namespace AtcTrainer.Core.Sim;

/// <summary>机组自己做的事：自动下高（AD）、自动减速（AS）。</summary>
public sealed partial class SimEngine
{
    /// <summary>规划用的下降坡度，英尺 / 海里。比 3 度（318）缓一些，留出减速的余量。</summary>
    private const double PlanSlope = 285;
    /// <summary>离入口这么远时应到最低高度，正好从下方截获下滑道。</summary>
    private const double LevelNm = 10;

    /// <summary>自动下高没写高度时下到这里，截获下滑道前不再低。</summary>
    internal double AutoFloorFt => RoundUp(Scenario.AirportElevationFt + 3000);

    /// <summary>到着陆跑道入口还要飞多少海里：沿剩余航路，再直线到入口；雷达引导时按直线算。不知道去哪里返回 null。</summary>
    internal double? RemainingNm(Aircraft ac, Pilot p)
    {
        if (ArrivalPoint(ac, p) is not { } end) return null;
        var at = ac.Position;
        var distance = 0.0;
        if (OnRoute(ac))
            for (var i = ac.RouteIndex; i < ac.Route.Count; i++)
            {
                distance += Geo.DistanceNm(at, ac.Route[i].Position);
                at = ac.Route[i].Position;
            }
        return distance + Geo.DistanceNm(at, end);
    }

    /// <summary>
    /// 前方各航路点（从 RouteIndex 起）的预计过点时刻，仿真时间。按现在的表速、高度和各段的风算，不计以后的升降和加减速；
    /// 被引导离开航路时按直飞下一点算。在地面时没有。
    /// </summary>
    public IReadOnlyList<TimeSpan> RouteTimes(Aircraft ac)
    {
        if (ac.OnGround || ac.IasKt < 40) return [];
        var tas = Atmosphere.IasToTas(ac.IasKt, ac.AltitudeFt);
        var times = new List<TimeSpan>();
        var at = ac.Position;
        var time = ac.Phase == FlightPhase.Pending ? ac.SpawnAt : Time;
        for (var i = ac.RouteIndex; i < ac.Route.Count; i++)
        {
            var to = ac.Route[i].Position;
            var track = Geo.BearingTrue(at, to);
            var cross = WindKt * Math.Sin((WindFromTrue - track) * Rad);
            var speed = Math.Max(40, Math.Sqrt(Math.Max(0, tas * tas - cross * cross)) - Headwind(track));
            time += TimeSpan.FromHours(Geo.DistanceNm(at, to) / speed);
            times.Add(time);
            at = to;
        }
        return times;
    }

    /// <summary>飞完航路后会自动进近。</summary>
    public bool WillApproach(Aircraft ac) => _pilots.TryGetValue(ac, out var p) && ac.Lateral == LateralMode.Route && p.RouteRunway is not null;

    private static bool OnRoute(Aircraft ac) =>
        ac.Lateral == LateralMode.Route || ac is { Lateral: LateralMode.Approach, LocalizerCaptured: false, AssignedHeadingMag: null };

    private LatLon? ArrivalPoint(Aircraft ac, Pilot p)
    {
        if ((ac.AssignedRunway ?? p.RouteRunway) is { } runway) return runway.Threshold;
        var airport = ac.Plan.Destination;
        if (Scenario.Runways.FirstOrDefault(r => airport.Length == 0 || r.Airport.Length == 0 || r.Airport == airport) is { } listed) return listed.Threshold;
        return airport.Length > 0 ? Nav.Find(airport, ac.Position)?.Position : null;
    }

    /// <summary>打开自动下高：已经在下降但还没到下降点的先改平。</summary>
    internal void StartAutoDescent(Aircraft ac, double floor)
    {
        ac.AutoDescendFt = floor;
        var p = _pilots[ac];
        p.Crossings.RemoveAll(c => c.FromProcedure); // 程序高度由自动下高自己看
        (p.ClimbViaFt, p.AutoTargetFt) = (null, null);
        ac.AssignedVsFpm = null;
        ac.Expedite = false;
        LevelOff(ac, floor);
        AutoDescend(ac, p);
    }

    /// <summary>正在往下降的，改成在当前高度附近改平（留出改平要用的高度），不低于 floor。</summary>
    internal static void LevelOff(Aircraft ac, double floor = 0)
    {
        if (ac.AssignedAltitudeFt >= ac.AltitudeFt) return;
        var room = Math.Min(0, ac.VerticalSpeedFpm) * ac.VerticalSpeedFpm / 9000;
        ac.AssignedAltitudeFt = Math.Min(ac.AltitudeFt, Math.Max(Math.Max(floor, ac.AssignedAltitudeFt), Math.Round((ac.AltitudeFt - room) / 100) * 100));
        ac.AssignedVsFpm = null;
    }

    /// <summary>按到跑道的距离和前方的过点高度决定何时下降、下到哪里。只下不上。</summary>
    private void AutoDescend(Aircraft ac, Pilot p)
    {
        p.AboveProfile = false;
        if (ac.AutoDescendFt is not { } floor) return;
        if (ac.GlideslopeCaptured || ac.Lateral == LateralMode.Pattern) { ac.AutoDescendFt = null; return; }
        var descending = p.AutoTargetFt == ac.AssignedAltitudeFt && ac.AltitudeFt > ac.AssignedAltitudeFt + 100;
        // 等待和盘旋时改平，高度由教员管；离开后再接着算
        if (ac.Lateral is LateralMode.Hold or LateralMode.Orbit)
        {
            if (descending) { LevelOff(ac); p.AutoTargetFt = null; }
            return;
        }
        if (RemainingNm(ac, p) is not { } remaining) return;

        var (target, profile) = (floor, floor + Math.Max(0, remaining - LevelNm) * PlanSlope);
        if (OnRoute(ac))
        {
            var (at, distance) = (ac.Position, 0.0);
            for (var i = ac.RouteIndex; i < ac.Route.Count; i++)
            {
                var leg = ac.Route[i];
                distance += Geo.DistanceNm(at, leg.Position);
                at = leg.Position;
                var limit = p.Crossings.Find(c => c.Leg == leg) is { } c ? new ProcedureAltitude(c.AltitudeFt, '=') : leg.Altitude;
                if (limit is not { } a) continue;
                if (a.Kind != '-') target = Math.Max(target, a.Feet);
                if (a.Kind != '+') profile = Math.Min(profile, a.Feet + Math.Max(0, distance - 2) * PlanSlope);
            }
        }
        // 被引离或改了航路，要飞的距离突然变长、前方限制变高：先改平等着
        if (descending && (target > ac.AssignedAltitudeFt || ac.AltitudeFt < profile - 3000)) { LevelOff(ac, target); p.AutoTargetFt = null; return; }
        if (ac.AltitudeFt <= target + 20 || ac.AltitudeFt < profile) return;
        p.AboveProfile = ac.AltitudeFt > profile + 300;
        ac.AssignedAltitudeFt = target;
        p.AutoTargetFt = target;
    }

    /// <summary>自动减速：离跑道越近越慢。截获航向道后由五边的减速规则接着管。</summary>
    private double SpeedForDistance(Aircraft ac, Pilot p) => RemainingNm(ac, p) switch
    {
        null or > 40 => double.MaxValue,
        > 28 => 250,
        > 20 => 220,
        > 12 => 200,
        _ => 180
    } * (p.Perf.ApproachIas / 137);
}
