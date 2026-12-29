using AtcTrainer.Core.Nav;

namespace AtcTrainer.Core.Sim;

public sealed partial class SimEngine
{
    /// <summary>固定步长（秒）：任何倍率下轨迹完全一致。</summary>
    private const double Step = 0.1;
    private const long StepTicks = TimeSpan.TicksPerSecond / 10;
    private const double Rad = Math.PI / 180;
    private const double FeetPerNm = 6076.12;
    private const double MaxBank = 25;
    private const double ThresholdCrossingFt = 50;
    /// <summary>五边上从这里开始减到进近速度。</summary>
    private const double FinalSpeedNm = 4.5;
    private static readonly double GlideTan = Math.Tan(3 * Rad);
    private long _accumulator;

    /// <summary>推进仿真。realElapsed 是真实时间，内部乘 Rate 并切成小步；暂停时不动。</summary>
    public void Tick(TimeSpan realElapsed)
    {
        if (Paused || realElapsed <= TimeSpan.Zero) return;
        _accumulator += (long)(realElapsed.Ticks * Rate);
        while (_accumulator >= StepTicks && !Paused)
        {
            _accumulator -= StepTicks;
            Time += TimeSpan.FromTicks(StepTicks);
            // 事件处理里可能增删航空器，倒序并检查下标
            for (var i = _aircraft.Count - 1; i >= 0; i--)
                if (i < _aircraft.Count) Advance(_aircraft[i]);
        }
        UpdateStatus();
    }

    private void Advance(Aircraft ac)
    {
        if (ac.Phase == FlightPhase.Pending)
        {
            if (Time < ac.SpawnAt) return;
            Enter(ac);
        }
        if (!_pilots.TryGetValue(ac, out var p)) return;
        RunQueue(ac, p);
        if (!_pilots.ContainsKey(ac)) return;
        RunTriggers(ac, p);
        if (!_pilots.ContainsKey(ac)) return;
        if (p.IdentUntil <= Time)
        {
            p.IdentUntil = null;
            if (ac.Transponder == TransponderMode.Ident) ac.Transponder = TransponderMode.ModeC;
        }

        switch (ac.Phase)
        {
            case FlightPhase.Parked: ac.GroundSpeedKt = ac.IasKt = ac.VerticalSpeedFpm = 0; break;
            case FlightPhase.Taxi: Taxi(ac, p); break;
            case FlightPhase.Takeoff: TakeoffRoll(ac, p); break;
            case FlightPhase.Rollout: Rollout(ac, p); break;
            default: Fly(ac, p); break;
        }
    }

    private static void Move(Aircraft ac) => ac.Position = Geo.Destination(ac.Position, ac.TrackTrue, ac.GroundSpeedKt * Step / 3600);

    // —— 空中 ——

    private void Fly(Aircraft ac, Pilot p)
    {
        var tas = Math.Max(40, Atmosphere.IasToTas(ac.IasKt, ac.AltitudeFt));
        var maxRate = Math.Min(3, 1091 * Math.Tan(MaxBank * Rad) / tas);

        var circling = p.CircleRemaining > 0;
        var desired = circling ? null : Navigate(ac, p, tas, maxRate);
        var before = ac.HeadingTrue;
        Turn(ac, p, tas, maxRate, desired);
        if (circling) p.CircleRemaining = Math.Max(0, p.CircleRemaining - Math.Abs(Geo.TurnDelta(before, ac.HeadingTrue)));
        AutoDescend(ac, p);
        MeetCrossing(ac, p);
        ClimbOrDescend(ac, p);
        Accelerate(ac, p);
        UpdateGroundVector(ac);
        Move(ac);

        if (p.Pattern is { Option: LandingOption.LowApproach, Leg: PatternLeg.Final } && ac.GlideslopeCaptured && ac.AltitudeFt <= Scenario.AirportElevationFt + 200)
        {
            Say(ac, L.F($"低空通场，跑道 {p.Pattern.Runway.Id}"));
            StartLap(ac, p);
            return;
        }
        if (!ac.GlideslopeCaptured || ac.AltitudeFt > Scenario.AirportElevationFt + 3) return;
        Landings++;
        ac.Phase = FlightPhase.Rollout;
        ac.AltitudeFt = Scenario.AirportElevationFt;
        ac.HeadingTrue = ac.TrackTrue = ac.AssignedRunway!.HeadingTrue;
        ac.VerticalSpeedFpm = ac.BankDeg = ac.PitchDeg = 0;
        if (p.Pattern?.Option == LandingOption.TouchAndGo)
        {
            Say(ac, L.F($"触地复飞，跑道 {ac.AssignedRunway.Id}"));
            RollAgain(ac, p);
        }
        else Say(ac, L.F($"已着陆，跑道 {ac.AssignedRunway.Id}"));
    }

    /// <summary>算出要飞的航向（真）；null 表示盘旋，一直转。</summary>
    private double? Navigate(Aircraft ac, Pilot p, double tas, double maxRate)
    {
        // 刚起飞，低于转弯高度时保持跑道方向
        if (p.TurnAltitudeFt is { } turnAltitude)
        {
            if (ac.AltitudeFt < turnAltitude) return p.HoldHeadingTrue;
            p.TurnAltitudeFt = null;
        }

        switch (ac.Lateral)
        {
            case LateralMode.Heading: return ac.AssignedHeadingMag is { } heading ? ToTrue(heading) : p.HoldHeadingTrue;
            case LateralMode.Orbit: return null;
            case LateralMode.Pattern: return FlyPattern(ac, p, tas, maxRate);
            case LateralMode.Hold: return FlyHold(ac, p, tas, maxRate);
            case LateralMode.Approach: return FlyApproach(ac, p, tas, maxRate);
            default:
                // 航路末尾写了 ILS：飞到最后一段就自动建立进近
                if (p.RouteRunway is { } runway && ac.RouteIndex >= ac.Route.Count - 1)
                {
                    ac.Lateral = LateralMode.Approach;
                    ac.AssignedRunway = runway;
                }
                return FlyRoute(ac, p, tas, maxRate);
        }
    }

    private double FlyRoute(Aircraft ac, Pilot p, double tas, double maxRate)
    {
        while (ac.RouteIndex < ac.Route.Count)
        {
            var target = ac.Route[ac.RouteIndex].Position;
            var next = ac.RouteIndex + 1 < ac.Route.Count ? ac.Route[ac.RouteIndex + 1].Position : (LatLon?)null;
            if (!Reached(ac, target, next, maxRate)) return Steer(Geo.BearingTrue(ac.Position, target), tas);
            p.Passed.Add(ac.Route[ac.RouteIndex]);
            ac.RouteIndex++;
            if (ac.RouteIndex < ac.Route.Count) continue;
            p.HoldHeadingTrue = ac.HeadingTrue;
            if (ac.Lateral != LateralMode.Route || p.RouteRunway is not null || p.RouteEndReported) continue;
            p.RouteEndReported = true;
            Say(ac, L.F($"航路飞完，保持航向 {HeadingText(ToMagnetic(ac.HeadingTrue))}，请指示"));
        }
        return p.HoldHeadingTrue;
    }

    /// <summary>到点判断：按到下一段的转角提前转弯；转弯半径以内已经飞过的也算到，免得绕圈。</summary>
    private static bool Reached(Aircraft ac, LatLon target, LatLon? next, double maxRate)
    {
        var distance = Geo.DistanceNm(ac.Position, target);
        if (distance < 0.1) return true;
        var radius = TurnRadius(ac.GroundSpeedKt, maxRate);
        if (distance > Math.Max(1, radius * 2)) return false;
        var bearing = Geo.BearingTrue(ac.Position, target);
        if (next is { } n && distance <= TurnLeadNm(radius, ac.Position, target, n)) return true;
        return distance < Math.Max(1, radius) && Math.Abs(Geo.TurnDelta(ac.TrackTrue, bearing)) > 90;
    }

    /// <summary>在 at 转向 next 要提前多少海里开始转。</summary>
    private static double TurnLeadNm(double radius, LatLon from, LatLon at, LatLon next) =>
        radius * Math.Tan(Math.Min(120, Math.Abs(Geo.TurnDelta(Geo.BearingTrue(from, at), Geo.BearingTrue(at, next)))) / 2 * Rad);

    private static double TurnRadius(double groundSpeed, double rateDegPerSec) => groundSpeed / 3600 / (rateDegPerSec * Rad);

    /// <summary>为保持航迹 track 需要的机头方向（修正侧风）。</summary>
    private double Steer(double track, double tas)
    {
        var sine = WindKt / tas * Math.Sin((WindFromTrue - track) * Rad);
        return Geo.Normalize360(track + Math.Asin(Math.Clamp(sine, -0.8, 0.8)) / Rad);
    }

    private double FlyHold(Aircraft ac, Pilot p, double tas, double maxRate)
    {
        var hold = p.Hold!;
        var turn = hold.Left ? TurnDirection.Left : TurnDirection.Right;
        var outbound = Steer(hold.InboundTrue + 180, tas);
        if (hold.Phase == HoldPhase.Outbound)
        {
            // 对正出航航向后开始计时：14000 英尺以下 1 分钟，以上 1.5 分钟
            if (Math.Abs(Geo.TurnDelta(ac.HeadingTrue, outbound)) < 10) hold.OutboundSeconds += Step;
            var done = hold.LegNm is { } leg
                ? hold.OutboundSeconds > 0 && Geo.DistanceNm(ac.Position, hold.Fix.Position) >= leg
                : hold.OutboundSeconds >= (ac.AltitudeFt > 14000 ? 90 : 60);
            if (!done) return outbound;
            hold.Phase = HoldPhase.Inbound;
            StartTurn(ac, p, Steer(hold.InboundTrue, tas), turn);
        }

        var bearing = Geo.BearingTrue(ac.Position, hold.Fix.Position);
        var distance = Geo.DistanceNm(ac.Position, hold.Fix.Position);
        var passed = distance < 0.15 || (p.TurnRemaining == 0 && distance < Math.Max(1, TurnRadius(ac.GroundSpeedKt, maxRate))
            && Math.Abs(Geo.TurnDelta(ac.TrackTrue, bearing)) > 90);
        if (passed)
        {
            if (hold is { Phase: HoldPhase.ToFix, FixedCourse: false }) hold.InboundTrue = ac.TrackTrue;
            hold.Phase = HoldPhase.Outbound;
            hold.OutboundSeconds = 0;
            outbound = Steer(hold.InboundTrue + 180, tas);
            StartTurn(ac, p, outbound, turn);
            return outbound;
        }
        if (hold.Phase == HoldPhase.ToFix || distance < 0.5) return Steer(bearing, tas);
        // 入航边：压住入航航迹
        var offset = Geo.CrossTrackNm(hold.Fix.Position, hold.InboundTrue, ac.Position);
        return Steer(hold.InboundTrue - Math.Clamp(offset * 40, -45, 45), tas);
    }

    private double FlyApproach(Aircraft ac, Pilot p, double tas, double maxRate)
    {
        var runway = ac.AssignedRunway!;
        var course = runway.HeadingTrue;
        var before = ToThreshold(ac);
        var offset = Geo.CrossTrackNm(runway.Threshold, course, ac.Position);

        if (!ac.LocalizerCaptured)
        {
            var angle = Geo.TurnDelta(course, ac.TrackTrue);
            // 压坡度要几秒，提前量 = 转弯半径部分 + 这几秒飞过的横向距离
            var lead = TurnRadius(ac.GroundSpeedKt, maxRate) * (1 - Math.Cos(angle * Rad))
                + ac.GroundSpeedKt / 3600 * 3 * Math.Abs(Math.Sin(angle * Rad));
            // 放宽：偏一点、已经穿过去、正在飞离都直接截获，自己压回来，不绕一圈重来。大角度切入时仍等到提前量再转
            var near = Math.Abs(offset) <= Math.Clamp(before * 0.2, 0.1, 2);
            var closing = offset * angle < 0;
            var capture = before is > 1 and < 35 && Math.Abs(angle) <= 100
                && (near && (!closing || Math.Abs(angle) <= 45) || closing && Math.Abs(offset) <= lead);
            if (!capture) return Intercept(ac, p, course, before, offset, tas, maxRate);
            ac.LocalizerCaptured = true;
            ac.Phase = FlightPhase.Approach;
            ac.AssignedHeadingMag = null;
            ac.Turn = TurnDirection.Shortest;
            p.TurnRemaining = 0;
            ac.RouteIndex = ac.Route.Count;
            Say(ac, L.F($"已截获 ILS{runway.Id} 航向道"));
        }

        if (!p.FinalSpeed && before < FinalSpeedNm)
        {
            p.FinalSpeed = true;
            ac.AssignedIasKt = ac.AssignedMach = null;
        }
        if (p.Pattern is not null && before is > 0.1 and < 0.5 && (Math.Abs(offset) > 0.06 || ac.AltitudeFt > GlidePath(before) + 250))
        {
            GoAround(ac, null);
            Say(ac, L.T("没有对正跑道，复飞"));
            return course;
        }
        if (p.LocalizerOnly)
        {
            if (before < 0)
            {
                EnterLateral(ac, LateralMode.Heading);
                ac.AssignedHeadingMag = ToMagnetic(course);
                Say(ac, L.T("已飞越跑道入口，没有进近许可，请指示"));
                return course;
            }
        }
        else if (!ac.GlideslopeCaptured)
        {
            var glide = GlidePath(before);
            // 真正到了下滑道附近才算截获；偏高的由 CaptureFromAbove 先追下来，免得报了截获却还高着
            if (ac.AltitudeFt >= glide - 100 && ac.AltitudeFt <= glide + (before < 2 ? 300 : 150))
            {
                ac.GlideslopeCaptured = true;
                ac.AssignedVsFpm = null;
                ac.Expedite = false;
                Say(ac, L.F($"已截获 ILS{runway.Id} 下滑道"));
            }
            else if (before < 1)
            {
                GoAround(ac, null);
                Say(ac, L.T("未能建立下滑道，复飞"));
                return course;
            }
            else if (before < 8 && ac.AltitudeFt > glide + before * 250 && !p.TooHighReported)
            {
                p.TooHighReported = true;
                Say(ac, L.F($"高于下滑道 {Units.FormatAltitude(ac.AltitudeFt - glide)} {Units.AltitudeUnit}"));
            }
        }
        if (p.STurns > 0 && before > 1.5)
        {
            if (offset * p.STurnSign > 0.25) { p.STurnSign = -p.STurnSign; p.STurns--; }
            return Steer(course + p.STurnSign * 35, tas);
        }
        p.STurns = 0;
        // 起落航线的五边短，修正要快些
        return Steer(course - Math.Clamp(offset * (p.Pattern is null ? 60 : 150), -25, 25), tas);
    }

    /// <summary>截获航向道之前：有指定航向就保持，有剩余航路就沿航路，都没有就自己切过去。</summary>
    private double Intercept(Aircraft ac, Pilot p, double course, double before, double offset, double tas, double maxRate)
    {
        if (ac.AssignedHeadingMag is { } heading) return ToTrue(heading);
        if (ac.RouteIndex < ac.Route.Count && !JoinsFinal(ac, course, before, offset)) return FlyRoute(ac, p, tas, maxRate);
        // 位置合适：30 度切入，近一些就 45 度；背着跑道飞的要多留转弯的距离
        var aside = Math.Abs(offset);
        var join = Math.Abs(Geo.TurnDelta(course, ac.TrackTrue)) > 100 ? 6 : 3;
        if (before > 8 && aside < before || before - aside * 1.8 > join) return Steer(course - Math.Sign(offset) * 30, tas);
        if (before - aside > join) return Steer(course - Math.Sign(offset) * 45, tas);
        // 太近或已飞过：先飞到五边 12 海里外、侧面 4 海里处，再切入
        var gate = Geo.Destination(ac.AssignedRunway!.Threshold, course + 180, Math.Clamp(before, 12, 25));
        gate = Geo.Destination(gate, course + (offset >= 0 ? 90 : -90), 4);
        return Steer(Geo.BearingTrue(ac.Position, gate), tas);
    }

    /// <summary>剩下的航路点都在五边延长线上：早点切上航向道，不直奔离跑道很近的最后一点。</summary>
    private static bool JoinsFinal(Aircraft ac, double course, double before, double offset)
    {
        var threshold = ac.AssignedRunway!.Threshold;
        for (var i = ac.RouteIndex; i < ac.Route.Count; i++)
            if (Math.Abs(Geo.CrossTrackNm(threshold, course, ac.Route[i].Position)) > 1) return false;
        // 30 度切入要用的距离，加 2 海里余量，要在第一个点之前切上
        return before - Math.Abs(offset) * 1.8 - 2 > -Geo.AlongTrackNm(threshold, course, ac.Route[ac.RouteIndex].Position);
    }

    private double GlidePath(double beforeThresholdNm) =>
        Scenario.AirportElevationFt + ThresholdCrossingFt + beforeThresholdNm * FeetPerNm * GlideTan;

    private static double ToThreshold(Aircraft ac) =>
        -Geo.AlongTrackNm(ac.AssignedRunway!.Threshold, ac.AssignedRunway.HeadingTrue, ac.Position);

    /// <summary>开始朝 desiredTrue 转。指定方向时记下还剩多少度。</summary>
    internal static void StartTurn(Aircraft ac, Pilot p, double desiredTrue, TurnDirection direction)
    {
        var delta = Geo.TurnDelta(ac.HeadingTrue, desiredTrue);
        p.TurnRemaining = direction switch
        {
            TurnDirection.Left when delta > 0 => delta - 360,
            TurnDirection.Right when delta < 0 => delta + 360,
            TurnDirection.Shortest => 0,
            _ => delta
        };
        ac.Turn = direction;
    }

    private static void Turn(Aircraft ac, Pilot p, double tas, double maxRate, double? desired)
    {
        double rate;
        if (desired is { } heading)
        {
            // 剩余不多时最短方向就是指定方向，交回普通逻辑，避免过冲后再绕一圈
            if (Math.Abs(p.TurnRemaining) < 60) { p.TurnRemaining = 0; ac.Turn = TurnDirection.Shortest; }
            var error = p.TurnRemaining != 0 ? p.TurnRemaining : Geo.TurnDelta(ac.HeadingTrue, heading);
            rate = Math.Clamp(error * 0.2, -maxRate, maxRate);
        }
        else rate = p.OrbitLeft ? -maxRate : maxRate;

        var bank = Math.Atan(rate * tas / 1091) / Rad;
        ac.BankDeg += Math.Clamp(bank - ac.BankDeg, -6 * Step, 6 * Step);
        var turned = 1091 * Math.Tan(ac.BankDeg * Rad) / tas * Step;
        ac.HeadingTrue = Geo.Normalize360(ac.HeadingTrue + turned);
        if (p.TurnRemaining != 0) p.TurnRemaining -= turned;
    }

    /// <summary>已在航向道上、比下滑道高：机组会自己加大下降率从上方截获，不受指定高度限制。</summary>
    private bool CaptureFromAbove(Aircraft ac) => !_pilots[ac].LocalizerOnly && ac is { LocalizerCaptured: true, GlideslopeCaptured: false }
        && ToThreshold(ac) is > 1 and < 35 and var before
        && ac.AltitudeFt - GlidePath(before) is > 0 and var high && high <= (before < 20 ? Math.Clamp(before * 350, 2500, 4500) : 800);

    /// <summary>沿下滑道飞的升降率，加上修正：偏高最多多下 1500 英尺 / 分（离地 1000 英尺以下 1000），偏低则下得缓一些。</summary>
    private double GlideRate(Aircraft ac) => -ac.GroundSpeedKt * GlideTan * FeetPerNm / 60
        - Math.Clamp((ac.AltitudeFt - GlidePath(ToThreshold(ac))) * 8, -500, ac.AltitudeFt < Scenario.AirportElevationFt + 1000 ? 1000 : 1500);

    /// <summary>没有指定时的下降率：不陡于 3 度；同时要减速就减半，慢下来才下得动。</summary>
    private double DescentRate(Aircraft ac, Pilot p)
    {
        var table = p.Perf.Fpm(false, ac.AltitudeFt);
        if (ac.Expedite) return table * 1.3;
        if (p.AboveProfile) return Math.Min(table, NormalDescent(ac) * 1.3);
        var rate = Math.Min(table, NormalDescent(ac));
        return ac.IasKt - TargetIas(ac, p) > 5 ? rate * 0.5 : rate;
    }

    /// <summary>3 度下降线对应的下降率。</summary>
    private static double NormalDescent(Aircraft ac) => Math.Max(60, ac.GroundSpeedKt) * 5.3;

    private void ClimbOrDescend(Aircraft ac, Pilot p)
    {
        double target;
        // 指定的升降率特别大时，变化和改平也相应加快
        var quick = Math.Max(1, Math.Abs(ac.AssignedVsFpm ?? 0) / 6000);
        if (ac.GlideslopeCaptured || CaptureFromAbove(ac)) target = GlideRate(ac);
        else
        {
            var delta = ac.AssignedAltitudeFt - ac.AltitudeFt;
            if (Math.Abs(delta) < 5 && Math.Abs(ac.VerticalSpeedFpm) < 200)
            {
                ac.AltitudeFt = ac.AssignedAltitudeFt;
                ac.VerticalSpeedFpm = 0;
                ac.AssignedVsFpm = null;
                ac.Expedite = false;
                ac.PitchDeg += Math.Clamp(2 - ac.PitchDeg, -Step, Step);
                return;
            }
            var climb = delta > 0;
            var limit = ac.AssignedVsFpm is { } vs ? Math.Abs(vs) : climb ? p.Perf.Fpm(true, ac.AltitudeFt) * (ac.Expedite ? 1.5 : 1) : DescentRate(ac, p);
            // 改平曲线：越接近目标越慢，升降率变化不超过约 75 英尺/分/秒，保证不过冲
            limit = Math.Min(limit, Math.Sqrt(9000 * quick * Math.Abs(delta) + 90000) - 300);
            target = climb ? limit : -limit;
        }
        // 平时柔和；加速升降、下滑道、起飞和复飞要快些
        double change = ac.Expedite || ac.LocalizerCaptured || (target > 0 && ac.AltitudeFt < Scenario.AirportElevationFt + 3000) ? 200 : 80;
        change *= quick;
        ac.VerticalSpeedFpm += Math.Clamp(target - ac.VerticalSpeedFpm, -change * Step, change * Step);
        ac.AltitudeFt += ac.VerticalSpeedFpm * Step / 60;
        var path = ac.VerticalSpeedFpm / (Math.Max(ac.GroundSpeedKt, 60) * 101.27) / Rad;
        ac.PitchDeg += Math.Clamp(Math.Clamp(path + (ac.IasKt < 180 ? 4 : 2), -8, 18) - ac.PitchDeg, -2 * Step, 2 * Step);
    }

    private void Accelerate(Aircraft ac, Pilot p)
    {
        var slow = ac.VerticalSpeedFpm < -1000 ? 0.6 : 0.9;
        var fast = ac.VerticalSpeedFpm > 1000 ? 0.7 : 1.2;
        ac.IasKt += Math.Clamp(TargetIas(ac, p) - ac.IasKt, -slow * Step, fast * Step);
    }

    private double TargetIas(Aircraft ac, Pilot p)
    {
        var assigned = ac.AssignedMach is { } mach ? Atmosphere.MachToIas(mach, ac.AltitudeFt) : ac.AssignedIasKt;
        // 教员指定多少就飞多少，不按机型性能限制
        return assigned ?? (ac.LocalizerCaptured && ToThreshold(ac) < FinalSpeedNm ? p.Perf.ApproachIas : AutoIas(ac, p));
    }

    private double AutoIas(Aircraft ac, Pilot p)
    {
        var delta = ac.AssignedAltitudeFt - ac.AltitudeFt;
        var regime = delta > 300 ? Regime.Climb : delta < -300 || ac.GlideslopeCaptured ? Regime.Descent : Regime.Cruise;
        var speed = p.Perf.Ias(regime, ac.AltitudeFt);
        // 10000 英尺以下 250 节；下降穿越前提前减速
        if (ac.AltitudeFt < 10000 || (ac.AltitudeFt < 11500 && ac.AssignedAltitudeFt < 10000)) speed = Math.Min(speed, 250);
        if (ac.AutoSpeed && !ac.LocalizerCaptured) speed = Math.Min(speed, SpeedForDistance(ac, p));
        // 平飞和下降只减不增：不自己超过剧本给的速度，下降后改平也不再加速
        if (regime == Regime.Climb) p.CarriedIas = null;
        else
        {
            speed = Math.Min(speed, p.CarriedIas ?? speed);
            p.CarriedIas = speed;
        }
        var scale = p.Perf.ApproachIas / 137;
        if (ac.Lateral == LateralMode.Pattern) speed = Math.Min(speed, p.Perf.ApproachIas * (p.Pattern!.Leg == PatternLeg.Base ? 1.1 : 1.25));
        if (ac.LocalizerCaptured)
        {
            var distance = ToThreshold(ac);
            speed = Math.Min(speed, (distance > 16 ? 210 : distance > 11 ? 190 : distance > 7 ? 170 : 155) * scale);
        }
        else if (ac is { Lateral: LateralMode.Approach, AssignedRunway: { } runway } && Geo.DistanceNm(ac.Position, runway.Threshold) < 25)
            speed = Math.Min(speed, 210 * scale);
        return Math.Clamp(speed, p.Perf.ApproachIas, p.Perf.MaxIas);
    }

    private double Headwind(double heading) => WindKt * Math.Cos((WindFromTrue - heading) * Rad);

    private void UpdateGroundVector(Aircraft ac)
    {
        var tas = Atmosphere.IasToTas(ac.IasKt, ac.AltitudeFt);
        var east = tas * Math.Sin(ac.HeadingTrue * Rad) - WindKt * Math.Sin(WindFromTrue * Rad);
        var north = tas * Math.Cos(ac.HeadingTrue * Rad) - WindKt * Math.Cos(WindFromTrue * Rad);
        ac.GroundSpeedKt = Math.Sqrt(east * east + north * north);
        ac.TrackTrue = Geo.Normalize360(Math.Atan2(east, north) / Rad);
    }

    // —— 机动状态切换（指令共用） ——

    /// <summary>清掉进近相关状态；已在下滑道上时改为保持当前高度。</summary>
    internal void CancelApproach(Aircraft ac)
    {
        if (ac.GlideslopeCaptured) ac.AssignedAltitudeFt = Math.Round(ac.AltitudeFt / 100) * 100;
        ac.LocalizerCaptured = ac.GlideslopeCaptured = false;
        _pilots[ac].TooHighReported = _pilots[ac].LocalizerOnly = _pilots[ac].FinalSpeed = false;
        _pilots[ac].STurns = 0;
        ac.AssignedRunway = null;
        if (ac.Phase == FlightPhase.Approach) ac.Phase = FlightPhase.Airborne;
    }

    /// <summary>离开当前横向模式，进入 mode；调用方再填具体目标。</summary>
    internal void EnterLateral(Aircraft ac, LateralMode mode)
    {
        var p = _pilots[ac];
        CancelApproach(ac);
        ac.Lateral = mode;
        ac.AssignedHeadingMag = null;
        ac.Turn = TurnDirection.Shortest;
        p.TurnRemaining = 0;
        p.Hold = null;
        p.CircleRemaining = 0;
        if (mode != LateralMode.Pattern) p.Pattern = null;
        if (mode != LateralMode.Route) { p.Crossings.Clear(); p.ClimbViaFt = null; }
        if (p.TurnAltitudeFt is null) p.HoldHeadingTrue = ac.HeadingTrue;
    }

    internal void GoAround(Aircraft ac, double? altitude)
    {
        var p = _pilots[ac];
        if (p.Pattern is not null)
        {
            StartLap(ac, p);
            if (altitude is { } feet) ac.AssignedAltitudeFt = feet;
            return;
        }
        var course = ac.LocalizerCaptured ? ac.AssignedRunway!.HeadingTrue : ac.HeadingTrue;
        EnterLateral(ac, LateralMode.Heading);
        p.RouteRunway = null;
        p.RouteRunwayId = null;
        ac.AssignedHeadingMag = ToMagnetic(course);
        ac.AssignedIasKt = ac.AssignedMach = ac.AssignedVsFpm = ac.AutoDescendFt = null;
        ac.AutoSpeed = false;
        ac.AssignedAltitudeFt = altitude ?? Math.Max(RoundUp(Scenario.AirportElevationFt + 3000), Math.Round(ac.AltitudeFt / 100) * 100);
    }

    // —— 地面 ——

    private void Taxi(Aircraft ac, Pilot p)
    {
        ac.VerticalSpeedFpm = 0;
        if (p.PushRemainingNm > 0)
        {
            ac.GroundSpeedKt = p.TaxiHeld ? 0 : 3;
            ac.Position = Geo.Destination(ac.Position, ac.HeadingTrue + 180, ac.GroundSpeedKt * Step / 3600);
            p.PushRemainingNm -= ac.GroundSpeedKt * Step / 3600;
            if (p.PushRemainingNm > 0) return;
            p.PushRemainingNm = ac.GroundSpeedKt = 0;
            Say(ac, L.T("推出完成，等待滑行"));
            return;
        }
        var moving = p.TaxiPath.Count > 0 && !p.TaxiHeld && !MustWait(ac, p);
        var speed = 0.0;
        if (moving)
        {
            var distance = Geo.DistanceNm(ac.Position, p.TaxiPath[0]);
            var error = Geo.TurnDelta(ac.HeadingTrue, Geo.BearingTrue(ac.Position, p.TaxiPath[0]));
            ac.HeadingTrue = Geo.Normalize360(ac.HeadingTrue + Math.Clamp(error, -15 * Step, 15 * Step));
            // 转大弯、接近目标点时放慢，避免绕着目标转圈
            speed = Math.Abs(error) > 60 ? 2 : Math.Abs(error) > 15 || distance < 0.05 ? 6 : 18;
        }
        ac.GroundSpeedKt += Math.Clamp(speed - ac.GroundSpeedKt, -3 * Step, 1.5 * Step);
        ac.IasKt = ac.GroundSpeedKt;
        ac.TrackTrue = ac.HeadingTrue;
        Move(ac);
        if (!moving || Geo.DistanceNm(ac.Position, p.TaxiPath[0]) > 0.008) return;

        p.TaxiPath.RemoveAt(0);
        if (p.TaxiPath.Count > 0) return;
        if (p is { DepartureRunway: { } lined, LineUp: true })
        {
            ac.HeadingTrue = ac.TrackTrue = lined.HeadingTrue;
            Say(ac, L.F($"已进跑道 {lined.Id}，等待起飞许可"));
        }
        else if (p.DepartureRunway is not null) BeginRoll(ac, p);
        else Say(ac, L.T("已滑到指定位置，等待指令"));
    }

    /// <summary>已在跑道前半段（含交叉口起飞）直接滑跑，否则先滑到入口。</summary>
    internal void ClearTakeoff(Aircraft ac, Runway runway, bool lineUp = false)
    {
        var p = _pilots[ac];
        p.DepartureRunway = runway;
        p.LineUp = lineUp;
        p.TaxiHeld = false;
        p.PushRemainingNm = 0;
        AllowCrossing(p, runway);
        // 正在滑向这条跑道就沿原路线继续
        var onTheWay = p.TaxiRunway == runway && p.TaxiPath.Count > 0;
        if (!onTheWay) p.TaxiPath.Clear();
        var along = Geo.AlongTrackNm(runway.Threshold, runway.HeadingTrue, ac.Position);
        var aside = Math.Abs(Geo.CrossTrackNm(runway.Threshold, runway.HeadingTrue, ac.Position));
        if (aside < 0.02 && along > -0.05 && along < runway.LengthNm * 0.5)
        {
            p.TaxiPath.Clear();
            if (!lineUp) { BeginRoll(ac, p); return; }
            ac.Phase = FlightPhase.Taxi;
            ac.HeadingTrue = ac.TrackTrue = runway.HeadingTrue;
            return;
        }
        if (!onTheWay) p.TaxiPath.Add(runway.Threshold);
        ac.Phase = FlightPhase.Taxi;
    }

    /// <summary>同一条道面（含另一头的编号）。</summary>
    internal static bool SameStrip(Runway a, Runway b) => a == b
        || Geo.DistanceNm(a.Threshold, b.Threshold) < 0.1 || Geo.DistanceNm(a.Threshold, b.End) < 0.3 && Geo.DistanceNm(a.End, b.Threshold) < 0.3;

    internal static void AllowCrossing(Pilot p, Runway runway)
    {
        p.HoldShort.RemoveAll(r => SameStrip(r, runway));
        if (p.HoldingShort is { } holding && SameStrip(holding, runway)) p.HoldingShort = null;
    }

    /// <summary>在跑道外等待，或让别的飞机先过。</summary>
    private bool MustWait(Aircraft ac, Pilot p)
    {
        if (p.GiveWayTo is { } other)
        {
            var distance = Geo.DistanceNm(ac.Position, other.Position);
            p.GiveWayNm = Math.Min(p.GiveWayNm, distance);
            if (_pilots.ContainsKey(other) && other.OnGround && distance < p.GiveWayNm + 0.03) return true;
            p.GiveWayTo = null;
        }
        if (p.HoldingShort is not null) return true;
        foreach (var r in p.HoldShort)
        {
            var along = Geo.AlongTrackNm(r.Threshold, r.HeadingTrue, ac.Position);
            var here = Geo.CrossTrackNm(r.Threshold, r.HeadingTrue, ac.Position);
            var there = Geo.CrossTrackNm(r.Threshold, r.HeadingTrue, p.TaxiPath[0]);
            if (along < -0.15 || along > r.LengthNm + 0.15 || Math.Abs(here) is < 0.02 or > 0.05) continue;
            if (Math.Sign(here) == Math.Sign(there) && Math.Abs(there) >= Math.Abs(here)) continue;
            p.HoldingShort = r;
            Say(ac, L.F($"在跑道 {r.Id} 外等待"));
            return true;
        }
        return false;
    }

    internal void CancelTakeoff(Aircraft ac)
    {
        var p = _pilots[ac];
        p.DepartureRunway = null;
        p.LineUp = false;
        p.Pattern = null;
        p.TaxiHeld = true;
        ac.Phase = FlightPhase.Taxi;
    }

    private static void BeginRoll(Aircraft ac, Pilot p)
    {
        ac.Phase = FlightPhase.Takeoff;
        ac.HeadingTrue = ac.TrackTrue = p.DepartureRunway!.HeadingTrue;
    }

    private void TakeoffRoll(Aircraft ac, Pilot p)
    {
        ac.IasKt += 4 * Step;
        ac.GroundSpeedKt = Math.Max(0, ac.IasKt - Headwind(ac.HeadingTrue));
        Move(ac);
        if (ac.IasKt < p.Perf.ApproachIas + 5) return;
        ac.Phase = FlightPhase.Airborne;
        p.HoldHeadingTrue = ac.HeadingTrue;
        p.TurnAltitudeFt = Scenario.AirportElevationFt + 500;
        p.DepartureRunway = null;
        Takeoffs++;
        if (p.Pattern is not null) StartLap(ac, p);
        Say(ac, L.T("离地"));
    }

    private void Rollout(Aircraft ac, Pilot p)
    {
        var stopAndGo = p.Pattern is { Option: LandingOption.StopAndGo };
        ac.GroundSpeedKt = Math.Max(stopAndGo ? 0 : 15, ac.GroundSpeedKt - 3.5 * Step);
        ac.IasKt = ac.GroundSpeedKt;
        Move(ac);
        if (stopAndGo)
        {
            if (ac.GroundSpeedKt > 0) return;
            if (p.Pattern!.StoppedSeconds == 0) Say(ac, L.F($"已停在跑道 {p.Pattern.Runway.Id} 上"));
            p.Pattern.StoppedSeconds += Step;
            if (p.Pattern.StopSeconds is { } wait && p.Pattern.StoppedSeconds >= wait) RollAgain(ac, p);
            return;
        }
        if (ac.GroundSpeedKt > 15) return;
        if (p.VacatedSeconds < 0)
        {
            p.VacatedSeconds = 0;
            Say(ac, L.F($"正在脱离跑道 {ac.AssignedRunway?.Id}"));
        }
        p.VacatedSeconds += Step;
        if (p.VacatedSeconds >= 20) Remove(ac);
    }

    // —— 状态文字 ——

    /// <summary>暂停时换了语言，重写各机的现状文字。</summary>
    public void RefreshStatus() => UpdateStatus();

    private void UpdateStatus()
    {
        foreach (var ac in _aircraft) UpdateStatus(ac);
    }

    private void UpdateStatus(Aircraft ac)
    {
        var p = _pilots[ac];
        ac.Status = ac.Phase switch
        {
            FlightPhase.Pending => L.F($"{Countdown(ac.SpawnAt - Time)}后入场"),
            FlightPhase.Parked => L.T("停放"),
            FlightPhase.Taxi => p.PushRemainingNm > 0 ? L.T("推出") : p.HoldingShort is { } h ? L.F($"跑道 {h.Id} 外等待") : p.GiveWayTo is { } g ? L.F($"让 {g.Callsign} 先行")
                : p is { LineUp: true, DepartureRunway: { } l } ? (p.TaxiPath.Count > 0 ? L.F($"进跑道 {l.Id}") : L.F($"跑道 {l.Id} 上等待")) : p.TaxiHeld ? L.T("滑行中停住") : p.DepartureRunway is { } r ? L.F($"滑向跑道 {r.Id}") : p.TaxiPath.Count > 0 ? L.T("滑行") : L.T("等待指令"),
            FlightPhase.Takeoff => L.F($"起飞滑跑 {p.DepartureRunway?.Id}"),
            FlightPhase.Rollout => p.Pattern is { StoppedSeconds: > 0 } ? L.T("停在跑道上") : p.VacatedSeconds >= 0 ? L.T("脱离跑道") : L.T("着陆滑跑"),
            _ => FlyingStatus(ac, p)
        };
    }

    private static string Countdown(TimeSpan left)
    {
        var seconds = Math.Max(0, (int)Math.Ceiling(left.TotalSeconds));
        return seconds >= 60 ? L.F($"{seconds / 60} 分 {seconds % 60:00} 秒") : L.F($"{seconds} 秒");
    }

    private string FlyingStatus(Aircraft ac, Pilot p) => p.CircleRemaining > 0 ? L.F($"{(p.OrbitLeft ? L.T("左") : L.T("右"))}转 360") : ac.Lateral switch
    {
        LateralMode.Pattern => PatternStatus(p.Pattern!),
        LateralMode.Approach when p.Pattern is { Leg: PatternLeg.Final } s && ac.GlideslopeCaptured => L.F($"五边 {s.Runway.Id}{OptionText(s)}"),
        LateralMode.Heading => L.F($"航向 {HeadingText(ac.AssignedHeadingMag ?? ToMagnetic(p.HoldHeadingTrue))}"),
        LateralMode.Orbit => p.OrbitLeft ? L.T("左盘旋") : L.T("右盘旋"),
        LateralMode.Hold => $"{(p.Hold!.Phase == HoldPhase.ToFix ? L.T("前往等待点") : p.Hold.Left ? L.T("左等待") : L.T("右等待"))} {p.Hold.Fix.Name}",
        LateralMode.Approach when ac.GlideslopeCaptured => L.F($"ILS{ac.AssignedRunway?.Id} 下滑道"),
        LateralMode.Approach when ac.LocalizerCaptured => L.F($"ILS{ac.AssignedRunway?.Id} 航向道"),
        LateralMode.Approach => L.F($"切入 ILS{ac.AssignedRunway?.Id}"),
        _ when ac.RouteIndex < ac.Route.Count => L.F($"飞往 {ac.Route[ac.RouteIndex].Name}"),
        _ when p.Tokens.Count > 0 && p.Tokens.TrueForAll(t => t.Leg is null) => L.T("航路点找不到，保持航向"),
        _ => L.T("航路飞完，保持航向")
    };
}
