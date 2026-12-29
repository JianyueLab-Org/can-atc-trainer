using AtcTrainer.Core;
using AtcTrainer.Core.Nav;
using AtcTrainer.Core.Scenarios;
using AtcTrainer.Core.Sim;

namespace AtcTrainer.Tests;

public class SimEngineTests
{
    private static readonly Runway Ils36L = new("ZBAA", "36L", new(40.0734377, 116.5741914), new(40.1020779, 116.5696804));
    private static LatLon OnFinal(double nm) => Geo.Destination(Ils36L.Threshold, Ils36L.HeadingTrue + 180, nm);

    private static NavDatabase Nav(double variation = -7) => new()
    {
        MagneticVariation = variation,
        Points =
        [
            new("P1", new(39.0, 116.0), NavKind.Fix), new("P2", new(39.3, 116.0), NavKind.Fix), new("P3", new(39.3, 116.5), NavKind.Fix),
            new("OFF", new(39.0, 117.0), NavKind.Fix), new("ZBAA", new(40.07, 116.6), NavKind.Airport), new("FAF", OnFinal(12), NavKind.Fix),
        ],
    };

    private static ScenarioAircraft Plane(string callsign = "CCA123") => new()
    {
        Callsign = callsign, Type = "A320", Position = new(38.5, 116.0), AltitudeFt = 9000, SpeedKt = 300, HeadingTrue = 0,
        Plan = new FlightPlan { Destination = "ZBAA", AircraftType = "A320/L" }
    };

    private static (SimEngine Sim, Aircraft Ac) Start(ScenarioAircraft plane, NavDatabase? nav = null)
    {
        var sim = new SimEngine { Random = new Random(1) };
        sim.SetNav(nav ?? Nav());
        sim.Load(new Scenario { AirportElevationFt = 115, Runways = [Ils36L], Aircraft = [plane] });
        sim.Paused = false;
        return (sim, sim.Aircraft[0]);
    }

    private static void Ok(SimEngine sim, Aircraft? ac, string text)
    {
        var result = sim.Execute(ac, text);
        Assert.True(result.Ok, result.Message);
    }

    private static void Run(SimEngine sim, double seconds) => sim.Tick(TimeSpan.FromSeconds(seconds));

    [Theory]
    [InlineData("TL 010", 10, -350)]
    [InlineData("TR 350", 350, 350)]
    [InlineData("TL 270", 270, -90)]
    [InlineData("TR 090", 90, 90)]
    [InlineData("FH 350", 350, -10)]
    public void TurnsTheRequestedWay(string command, double target, double expectedTurn)
    {
        var (sim, ac) = Start(Plane(), Nav(0));
        Ok(sim, ac, command);
        double total = 0, last = ac.HeadingTrue;
        for (var i = 0; i < 400; i++)
        {
            Run(sim, 1);
            total += Geo.TurnDelta(last, ac.HeadingTrue);
            last = ac.HeadingTrue;
        }
        Assert.InRange(Math.Abs(Geo.TurnDelta(ac.HeadingTrue, target)), 0, 0.5);
        Assert.InRange(total, expectedTurn - 1, expectedTurn + 1);
    }

    [Fact]
    public void HeadingIsMagnetic()
    {
        var (sim, ac) = Start(Plane());
        Ok(sim, ac, "FH 090");
        Run(sim, 120);
        Assert.Equal(83, ac.HeadingTrue, 0.5);
        Assert.Equal(90, ac.AssignedHeadingMag);
    }

    [Theory]
    [InlineData("C 150", 15000)]
    [InlineData("D 3000", 3000)]
    [InlineData("D 3000,EX", 3000)]
    [InlineData("A 92", 9200)]
    [InlineData("A 900FT", 900)]
    public void ReachesAltitudeWithoutOvershoot(string command, double target)
    {
        var (sim, ac) = Start(Plane());
        Ok(sim, ac, command);
        double low = 9000, high = 9000;
        for (var i = 0; i < 900; i++)
        {
            Run(sim, 1);
            low = Math.Min(low, ac.AltitudeFt);
            high = Math.Max(high, ac.AltitudeFt);
        }
        Assert.Equal(target, ac.AltitudeFt, 1.0);
        Assert.Equal(0, ac.VerticalSpeedFpm);
        Assert.True(low >= Math.Min(target, 9000) - 6 && high <= Math.Max(target, 9000) + 6, $"{low}..{high}");
        Assert.False(ac.Expedite);
    }

    [Fact]
    public void WrongDirectionAltitudeIsRejected()
    {
        var (sim, ac) = Start(Plane());
        Assert.False(sim.Execute(ac, "C 50").Ok);
        Assert.False(sim.Execute(ac, "D 150").Ok);
        Assert.Equal(9000, ac.AssignedAltitudeFt);
    }

    [Theory]
    [InlineData(-6, 30, 0, 0)]
    [InlineData(6, -40, 0, 0)]
    [InlineData(-6, 80, 0, 0)]
    [InlineData(-6, 30, 270, 25)]
    [InlineData(6, -30, 180, 20)]
    public void VectoredAircraftCapturesIlsAndLands(double offset, double angle, double windFrom, double wind)
    {
        var course = Ils36L.HeadingTrue;
        var (sim, ac) = Start(Plane() with
        {
            Position = Geo.Destination(OnFinal(22), course + 90, offset), AltitudeFt = 3000, SpeedKt = 210, HeadingTrue = course + angle
        });
        (sim.WindFromTrue, sim.WindKt) = (windFrom, wind);
        var messages = new List<string>();
        sim.PilotMessage += (_, m) => messages.Add(m);
        Ok(sim, ac, "PH, ILS 36L");
        double overshoot = 0;
        for (var i = 0; i < 1200 && ac.Phase != FlightPhase.Rollout; i++)
        {
            Run(sim, 1);
            overshoot = Math.Max(overshoot, -Math.Sign(offset) * Geo.CrossTrackNm(Ils36L.Threshold, course, ac.Position));
        }
        Assert.Equal(FlightPhase.Rollout, ac.Phase);
        Assert.InRange(overshoot, 0, 0.4);
        Assert.InRange(Geo.AlongTrackNm(Ils36L.Threshold, course, ac.Position), 0, 0.5);
        Assert.InRange(Math.Abs(Geo.CrossTrackNm(Ils36L.Threshold, course, ac.Position)), 0, 0.02);
        Assert.InRange(ac.GroundSpeedKt, 110, 170);
        Assert.Contains(messages, m => m.Contains("航向道"));
        Assert.Contains(messages, m => m.Contains("下滑道"));
        Run(sim, 120);
        Assert.Empty(sim.Aircraft);
    }

    [Fact]
    public void RouteEndingWithIlsLandsOnItsOwn()
    {
        var (sim, ac) = Start(Plane() with { Position = OnFinal(30), AltitudeFt = 3000, Route = "FAF ZBAA ILS36L", RequestedAltitudeFt = 115 });
        Assert.Equal(["FAF"], ac.Route.Select(l => l.Name));
        Assert.Equal(3000, ac.AssignedAltitudeFt); // REQALT 是机场标高，不能一入场就下降
        for (var i = 0; i < 1500 && ac.Phase != FlightPhase.Rollout; i++) Run(sim, 1);
        Assert.Equal(FlightPhase.Rollout, ac.Phase);
    }

    [Theory]
    [InlineData(5, 10)]  // 反方向、离五边太近，要自己绕出去再切
    [InlineData(-5, 0)]
    public void ApproachWithoutVectorsFindsItsOwnWay(double offset, double distance)
    {
        var course = Ils36L.HeadingTrue;
        var (sim, ac) = Start(Plane() with
        {
            Position = Geo.Destination(OnFinal(distance), course + 90, offset), AltitudeFt = 3000, SpeedKt = 210, HeadingTrue = course + 180,
            Route = "ZBAA ILS36L"
        });
        for (var i = 0; i < 2400 && ac.Phase != FlightPhase.Rollout; i++) Run(sim, 1);
        Assert.Equal(FlightPhase.Rollout, ac.Phase);
    }

    [Fact]
    public void TooHighOnFinalGoesAround()
    {
        var (sim, ac) = Start(Plane() with { Position = OnFinal(30), AltitudeFt = 17700, Route = "FAF ZBAA ILS36L" });
        var messages = new List<string>();
        sim.PilotMessage += (_, m) => messages.Add(m);
        Run(sim, 700);
        Assert.Contains(messages, m => m.Contains("复飞"));
        Assert.Equal(LateralMode.Heading, ac.Lateral);
        Assert.Equal(17700, ac.AltitudeFt, 1.0);
    }

    [Fact]
    public void SlightlyHighAircraftCapturesFromAbove()
    {
        var (sim, ac) = Start(Plane() with { Position = OnFinal(16), AltitudeFt = 3300, SpeedKt = 200, HeadingTrue = Ils36L.HeadingTrue });
        Ok(sim, ac, "A 35, ILS 36L");
        for (var i = 0; i < 700 && ac.Phase != FlightPhase.Rollout; i++) Run(sim, 1);
        Assert.Equal(FlightPhase.Rollout, ac.Phase);

        (sim, ac) = Start(Plane() with { Position = OnFinal(9), AltitudeFt = 3600, SpeedKt = 180, HeadingTrue = Ils36L.HeadingTrue });
        Ok(sim, ac, "ILS 36L");
        for (var i = 0; i < 700 && ac.Phase != FlightPhase.Rollout; i++) Run(sim, 1);
        Assert.Equal(FlightPhase.Rollout, ac.Phase);
    }

    /// <summary>偏一点、高一点、已经穿过航向道，都应直接截获落地，不绕圈也不复飞。</summary>
    [Theory]
    [InlineData(14, 0.8, 0, 3000)]    // 平行偏在一侧
    [InlineData(14, 0.5, 30, 3000)]   // 已经穿过，正在飞离
    [InlineData(12, 0.3, 90, 3000)]   // 垂直穿过
    [InlineData(6, -0.7, -20, 2000)]
    [InlineData(12, 0, 0, 5500)]      // 高约 1600
    [InlineData(8, 0.8, 0, 4000)]     // 又高又偏
    [InlineData(5, 0, 0, 2600)]
    public void SloppyInterceptStillLands(double distance, double offset, double angle, double altitude)
    {
        var course = Ils36L.HeadingTrue;
        var (sim, ac) = Start(Plane() with
        {
            Position = Geo.Destination(OnFinal(distance), course + 90, offset), AltitudeFt = altitude, SpeedKt = 180, HeadingTrue = course + angle
        });
        var messages = new List<string>();
        sim.PilotMessage += (_, m) => messages.Add(m);
        Ok(sim, ac, "PH, ILS 36L");
        double turned = 0, last = ac.HeadingTrue;
        for (var i = 0; i < 600 && ac.Phase != FlightPhase.Rollout; i++)
        {
            Run(sim, 1);
            turned += Math.Abs(Geo.TurnDelta(last, ac.HeadingTrue));
            last = ac.HeadingTrue;
        }
        Assert.DoesNotContain(messages, m => m.Contains("复飞"));
        Assert.Equal(FlightPhase.Rollout, ac.Phase);
        Assert.InRange(turned, 0, 200);
        Assert.InRange(Geo.AlongTrackNm(Ils36L.Threshold, course, ac.Position), 0, 0.5);
        Assert.InRange(Math.Abs(Geo.CrossTrackNm(Ils36L.Threshold, course, ac.Position)), 0, 0.03);
    }

    /// <summary>从上方截获：报了截获就应该真在下滑道上，之后一直压住，不带着高度往下跟。</summary>
    [Theory]
    [InlineData(20, 700, 210)]
    [InlineData(14, 1500, 210)]
    [InlineData(14, 4000, 210)]
    [InlineData(10, 700, 180)]
    [InlineData(10, 2400, 180)]
    [InlineData(7, 700, 160)]
    public void CapturedMeansOnTheGlideslope(double distance, double high, double speed)
    {
        static double Path(double nm) => 115 + 50 + nm * 6076.12 * Math.Tan(3 * Math.PI / 180);
        var (sim, ac) = Start(Plane() with { Position = OnFinal(distance), AltitudeFt = Path(distance) + high, SpeedKt = speed, HeadingTrue = Ils36L.HeadingTrue });
        Ok(sim, ac, "PH, ILS 36L");
        var worst = 0.0;
        for (var i = 0; i < 900 && ac.Phase != FlightPhase.Rollout; i++)
        {
            Run(sim, 1);
            var before = -Geo.AlongTrackNm(Ils36L.Threshold, Ils36L.HeadingTrue, ac.Position);
            if (ac.GlideslopeCaptured && before > 0) worst = Math.Max(worst, ac.AltitudeFt - Path(before));
        }
        Assert.Equal(FlightPhase.Rollout, ac.Phase);
        Assert.InRange(worst, 0, 160);
    }

    /// <summary>教员填多少就是多少：不按机型性能、机场标高或升限拒绝，也不悄悄改小。</summary>
    [Theory]
    [InlineData("SLN 600, CMN 80000FT", 600, 80000)]
    [InlineData("SLN 50, CMN 9000", 50, 9000)]
    [InlineData("SLN 900, CMN 0", 900, 0)]
    [InlineData("SLN 999999999, CMN 999999999", 999999999, 999999999)]
    [InlineData("SLN 1, CMN 99999", 1, 99999)]
    public void AnyAltitudeAndSpeedIsFlown(string command, double knots, double feet)
    {
        var (sim, ac) = Start(Plane());
        Ok(sim, ac, command);
        Run(sim, 60);
        Assert.Equal((knots, feet), (ac.IasKt, ac.AltitudeFt));
        foreach (var v in new[] { ac.Position.Lat, ac.Position.Lon, ac.GroundSpeedKt, ac.TrackTrue, ac.HeadingTrue, ac.PitchDeg, ac.BankDeg }) Assert.True(double.IsFinite(v));
        sim.Snapshot();
    }

    [Fact]
    public void AnyRateAndMachIsAccepted()
    {
        var (sim, ac) = Start(Plane());
        Ok(sim, ac, "C 60000FT, VS 20000, M 1.5");
        double top = 0, fastest = 0;
        for (var i = 0; i < 900; i++) { Run(sim, 1); top = Math.Max(top, ac.AltitudeFt); fastest = Math.Max(fastest, ac.VerticalSpeedFpm); }
        Assert.InRange(top, 59990, 60010);
        Assert.InRange(fastest, 15000, 20001);
        Assert.Equal(1.5, ac.AssignedMach);
    }

    /// <summary>原来的速度指令到 4.5 海里取消；之后再指定的照飞到落地。</summary>
    [Fact]
    public void SpeedGivenOnShortFinalIsKept()
    {
        var (sim, ac) = Start(Plane() with { Position = OnFinal(10), AltitudeFt = 3000, SpeedKt = 200, HeadingTrue = Ils36L.HeadingTrue });
        Ok(sim, ac, "ILS 36L, S 200");
        double Before() => -Geo.AlongTrackNm(Ils36L.Threshold, Ils36L.HeadingTrue, ac.Position);
        while (Before() > 4.6) Run(sim, 1);
        Assert.Equal(200, ac.IasKt, 1.0);
        while (Before() > 4) Run(sim, 1);
        Assert.Null(ac.AssignedIasKt);
        Ok(sim, ac, "S 220");
        while (Before() > 0.3) Run(sim, 1);
        Assert.Equal(220, ac.IasKt, 1.0);
        for (var i = 0; i < 60 && ac.Phase != FlightPhase.Rollout; i++) Run(sim, 1);
        Assert.Equal(FlightPhase.Rollout, ac.Phase);
    }

    [Fact]
    public void EstimatedFixTimesMatchTheFlight()
    {
        var (sim, ac) = Start(Plane() with { Route = "P1 P2 P3" });
        (sim.WindFromTrue, sim.WindKt) = (300, 40);
        Run(sim, 90); // 等速度稳定
        var times = sim.RouteTimes(ac);
        Assert.Equal(3, times.Count);
        // 转弯前就切到下一点，所以按离该点最近的时刻比
        var fixes = ac.Route.Select(l => l.Position).ToArray();
        var closest = fixes.Select(_ => (Nm: double.MaxValue, At: TimeSpan.Zero)).ToArray();
        for (var second = 0; second < 2000; second++)
        {
            Run(sim, 1);
            for (var i = 0; i < fixes.Length; i++)
                if (Geo.DistanceNm(ac.Position, fixes[i]) is var nm && nm < closest[i].Nm) closest[i] = (nm, sim.Time);
        }
        for (var i = 0; i < fixes.Length; i++) Assert.InRange(Math.Abs((closest[i].At - times[i]).TotalSeconds), 0, 20);
        Assert.Empty(sim.RouteTimes(ac));
    }

    [Fact]
    public void CancelAndGoAroundLeaveTheGlideslope()
    {
        var (sim, ac) = Start(Plane() with { Position = OnFinal(12), AltitudeFt = 3000, SpeedKt = 200, HeadingTrue = Ils36L.HeadingTrue });
        Ok(sim, ac, "ILS 36L");
        while (!ac.GlideslopeCaptured || ac.AltitudeFt > 2000) Run(sim, 1);
        Assert.False(sim.Execute(ac, "D 10").Ok);
        Ok(sim, ac, "GA 4000FT");
        Run(sim, 240);
        Assert.Equal(4000, ac.AltitudeFt, 1.0);
        Assert.Equal(FlightPhase.Airborne, ac.Phase);
        Assert.False(sim.Execute(ac, "XAPP").Ok);
    }

    [Fact]
    public void RequestedAltitudeWellAboveFieldIsATarget()
    {
        var (_, ac) = Start(Plane() with { AltitudeFt = 17700, RequestedAltitudeFt = 11800 });
        Assert.Equal(11800, ac.AssignedAltitudeFt);
    }

    [Fact]
    public void MissingSpeedComesFromPerformance()
    {
        var (_, jet) = Start(Plane() with { AltitudeFt = 17700, SpeedKt = 0 });
        Assert.Equal(250, jet.IasKt, 1.0); // 剧本没写速度
        Assert.InRange(jet.GroundSpeedKt, 310, 340);
        var (_, given) = Start(Plane() with { SpeedKt = 260 });
        Assert.Equal(260, given.GroundSpeedKt, 1.0);
    }

    [Fact]
    public void ReactionDelayQueuesAndNewCommandReplacesOld()
    {
        var (sim, ac) = Start(Plane() with { DelayMin = 5, DelayMax = 5 });
        Ok(sim, ac, "FH 090, D 60");
        Assert.Equal(2, ac.PendingCommands);
        Assert.Null(ac.AssignedHeadingMag);
        Run(sim, 2);
        Ok(sim, ac, "FH 180");
        Assert.Equal(2, ac.PendingCommands); // 旧航向作废，高度还在
        Run(sim, 3.2);
        Assert.Equal(6000, ac.AssignedAltitudeFt);
        Assert.Null(ac.AssignedHeadingMag);
        Assert.Equal(1, ac.PendingCommands);
        Run(sim, 2);
        Assert.Equal(180, ac.AssignedHeadingMag);
        Assert.Equal(0, ac.PendingCommands);

        sim.UseReactionDelay = false;
        Ok(sim, ac, "FH 270");
        Assert.Equal(270, ac.AssignedHeadingMag);
    }

    [Fact]
    public void BatchIsAllOrNothing()
    {
        var (sim, ac) = Start(Plane());
        Assert.False(sim.Execute(ac, "FH 090, C ABC").Ok);
        Assert.False(sim.Execute(ac, "FH 090; NOPE").Ok);
        Assert.False(sim.Execute(ac, "FH 361").Ok);
        Assert.Null(ac.AssignedHeadingMag);
        Assert.False(sim.Execute(null, "FH 090").Ok);
        Assert.True(sim.Execute(null, "RATE 4, PAUSE").Ok);
        Assert.Equal(4, sim.Rate);
        Assert.True(sim.Paused);
        Assert.False(sim.Execute(ac, "DEL, FH 090").Ok);
    }

    [Fact]
    public void DirectSkipsAheadOrInserts()
    {
        var (sim, ac) = Start(Plane() with { Route = "P1 P2 P3 ZBAA" });
        Ok(sim, ac, "DCT P3");
        Assert.Equal("P3", ac.Route[ac.RouteIndex].Name);
        Ok(sim, ac, "DCT P1");
        Ok(sim, ac, "DCT OFF");
        Assert.Equal(["OFF", "P1", "P2", "P3"], ac.Route.Select(l => l.Name));
        Assert.Equal(0, ac.RouteIndex);
        Assert.False(sim.Execute(ac, "DCT XXXXX").Ok);
        Ok(sim, ac, "FH 200");
        Assert.Equal(LateralMode.Heading, ac.Lateral);
        Ok(sim, ac, "RR");
        Assert.Equal(LateralMode.Route, ac.Lateral);
    }

    [Fact]
    public void FliesRouteToTheEnd()
    {
        var (sim, ac) = Start(Plane() with { Route = "P1 P2 P3" });
        double closest = 99;
        for (var i = 0; i < 1500; i++)
        {
            Run(sim, 1);
            closest = Math.Min(closest, Geo.DistanceNm(ac.Position, new(39.3, 116.5)));
        }
        Assert.Equal(3, ac.RouteIndex);
        Assert.InRange(closest, 0, 0.3);
    }

    [Fact]
    public void RouteIsResolvedOnceNavArrives()
    {
        var sim = new SimEngine();
        var warnings = sim.Load(new Scenario { Runways = [Ils36L], Aircraft = [Plane() with { Route = "P1 P2" }] });
        Assert.Contains(warnings, w => w.Contains("P1 P2"));
        sim.SetNav(Nav());
        Assert.Equal(["P1", "P2"], sim.Aircraft[0].Route.Select(l => l.Name));
        Assert.Equal(0, sim.Aircraft[0].RouteIndex);
    }

    [Fact]
    public void SnapshotRoundTrips()
    {
        var (sim, ac) = Start(Plane() with { Route = "P1 P2 P3 ZBAA ILS36L", ExtraLines = ["SIMDATA:x"] });
        sim.Add(Plane("CES1") with { StartMinutes = 30 });
        Ok(sim, ac, "D 70");
        while (ac.RouteIndex < 1) Run(sim, 1);
        var snapshot = sim.Snapshot();
        var copy = new SimEngine();
        copy.SetNav(Nav());
        Assert.Empty(copy.Load(snapshot));
        var b = copy.Aircraft[0];
        Assert.Equal(["P2", "P3"], b.Route.Select(l => l.Name));
        Assert.Equal(ac.Position, b.Position);
        Assert.Equal(7000, b.AssignedAltitudeFt);
        Assert.Equal(ac.GroundSpeedKt, b.GroundSpeedKt, 1.0);
        Assert.Equal("36L", b.AssignedRunway?.Id);
        Assert.Equal(["SIMDATA:x"], snapshot.Aircraft[0].ExtraLines);
        Assert.Equal(FlightPhase.Pending, copy.Aircraft[1].Phase);
        Assert.InRange(snapshot.Aircraft[1].StartMinutes, 0.1, 30);
    }

    [Fact]
    public void RateDoesNotChangeTheTrack()
    {
        var (one, a) = Start(Plane() with { Route = "P1 P2 P3" });
        var (four, b) = Start(Plane() with { Route = "P1 P2 P3" });
        four.Rate = 4;
        Ok(one, a, "C 120");
        Ok(four, b, "C 120");
        for (var i = 0; i < 6000; i++) Run(one, 0.1);
        for (var i = 0; i < 1500; i++) Run(four, 0.1);
        Assert.Equal(one.Time, four.Time);
        Assert.Equal(a.Position, b.Position);
        Assert.Equal(a.AltitudeFt, b.AltitudeFt);
    }

    [Theory]
    [InlineData("L", -1)]
    [InlineData("R", 1)]
    public void HoldStaysNearTheFixAndResumesAfterIt(string side, int sign)
    {
        var (sim, ac) = Start(Plane() with { Route = "P1 P2 P3" });
        Ok(sim, ac, "HOLD P1 " + side);
        Run(sim, 700);
        var (passes, inside, turned) = (0, false, 0.0);
        for (var i = 0; i < 1500; i++)
        {
            var last = ac.HeadingTrue;
            Run(sim, 1);
            turned += Geo.TurnDelta(last, ac.HeadingTrue);
            var distance = Geo.DistanceNm(ac.Position, new(39.0, 116.0));
            Assert.InRange(distance, 0, 14);
            if (distance < 0.5 && !inside) passes++;
            inside = distance < 0.5;
        }
        Assert.InRange(passes, 3, 7);
        Assert.True(turned * sign > 900, $"总转角 {turned:0}");
        Ok(sim, ac, "RR");
        Assert.Equal("P2", ac.Route[ac.RouteIndex].Name);
    }

    [Fact]
    public void DepartsFromTheGround()
    {
        var beside = Geo.Destination(Ils36L.Threshold, 90, 0.1);
        var (sim, ac) = Start(Plane() with { Position = beside, AltitudeFt = 0, SpeedKt = 0, Route = "P3", Plan = new FlightPlan { Departure = "ZBAA" } });
        Assert.Equal(FlightPhase.Parked, ac.Phase);
        Assert.Equal(115, ac.AltitudeFt);
        Ok(sim, ac, "CTO 36L 59");
        Assert.Equal(FlightPhase.Taxi, ac.Phase);
        Run(sim, 420);
        Assert.Equal(FlightPhase.Airborne, ac.Phase);
        Assert.Equal(5900, ac.AltitudeFt, 1.0);
        Assert.Equal("飞往 P3", ac.Status);
    }

    [Fact]
    public void GlobalAddPutsAircraftOnFinal()
    {
        var (sim, _) = Start(Plane());
        Ok(sim, null, "ADD CSN88 B738 36L/10");
        var added = sim.Find("CSN88")!;
        Assert.Equal(FlightPhase.Airborne, added.Phase);
        for (var i = 0; i < 600 && added.Phase != FlightPhase.Rollout; i++) Run(sim, 1);
        Assert.Equal(FlightPhase.Rollout, added.Phase);
        Assert.False(sim.Execute(null, "ADD CSN88 B738 36L/10").Ok);
        Ok(sim, null, "ADD CSN89 B738 P1/090/20 5000 270");
        Assert.Equal(20, Geo.DistanceNm(sim.Find("CSN89")!.Position, new(39.0, 116.0)), 0.1);
    }

    [Fact]
    public void FindNeedsAUniquePart()
    {
        var (sim, ac) = Start(Plane());
        sim.Add(Plane("CCA1234"));
        Assert.Same(ac, sim.Find("cca123"));
        Assert.Null(sim.Find("CCA"));
        Assert.Equal("CCA1234", sim.Find("234")?.Callsign);
    }

    [Fact]
    public void TransponderSpeedAndCompactForms()
    {
        var (sim, ac) = Start(Plane());
        Ok(sim, ac, "SQ 2101, ID, FH090, S 210KT");
        Assert.Equal(("2101", TransponderMode.Ident, 90.0, 210.0), (ac.Squawk, ac.Transponder, ac.AssignedHeadingMag, ac.AssignedIasKt));
        Run(sim, 120);
        Assert.Equal(TransponderMode.ModeC, ac.Transponder);
        Assert.Equal(210, ac.IasKt, 1.0);
        Assert.False(sim.Execute(ac, "SQ 2189").Ok);
        Ok(sim, ac, "EX");
        Assert.True(ac.Expedite);
        Ok(sim, ac, "EX");
        Assert.False(ac.Expedite);
    }
}
