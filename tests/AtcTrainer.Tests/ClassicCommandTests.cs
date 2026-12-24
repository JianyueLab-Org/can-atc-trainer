using AtcTrainer.Core;
using AtcTrainer.Core.Nav;
using AtcTrainer.Core.Scenarios;
using AtcTrainer.Core.Sim;

namespace AtcTrainer.Tests;

/// <summary>ATCTrainer 习惯的指令。</summary>
public class ClassicCommandTests
{
    private static readonly Runway R36L = new("ZBAA", "36L", new(40.0734377, 116.5741914), new(40.1020779, 116.5696804));
    private static readonly double Course = R36L.HeadingTrue;
    private static LatLon At(double along, double right) => Geo.Destination(Geo.Destination(R36L.Threshold, Course, along), Course + 90, right);

    private static ScenarioAircraft Plane(string type = "A320") => new()
    {
        Callsign = "CCA123", Type = type, Position = new(38.5, 116.0), AltitudeFt = 9000, SpeedKt = 300, HeadingTrue = 0,
        Plan = new FlightPlan { Destination = "ZBAA", AircraftType = type }
    };

    private static ScenarioAircraft Parked(double along = 0, double right = 0.2, string type = "A320") =>
        Plane(type) with { Position = At(along, right), AltitudeFt = 0, SpeedKt = 0, HeadingTrue = Course + 90 };

    private sealed class Rig
    {
        public SimEngine Sim { get; } = new() { Random = new Random(1) };
        public Aircraft Ac { get; }
        public List<string> Said { get; } = [];

        public Rig(ScenarioAircraft plane)
        {
            Sim.SetNav(new NavDatabase
            {
                MagneticVariation = -7,
                Points = [new("P1", new(39.0, 116.0), NavKind.Fix), new("P2", new(39.5, 116.0), NavKind.Fix), new("P3", new(39.5, 116.5), NavKind.Fix), new("P4", new(39.8, 116.5), NavKind.Fix)],
                Procedures = [new(ProcedureKind.Star, "ZBAA", "36L", "ARR1A", ["P2", "P3", "P4"])]
            });
            Sim.Load(new Scenario { AirportElevationFt = 115, Runways = [R36L], Aircraft = [plane] });
            Sim.Paused = false;
            Sim.PilotMessage += (_, m) => Said.Add(m);
            Ac = Sim.Aircraft[0];
        }

        public string Ok(string text)
        {
            var result = Sim.Execute(Ac, text);
            Assert.True(result.Ok, result.Message);
            return result.Message;
        }

        public string Bad(string text)
        {
            var result = Sim.Execute(Ac, text);
            Assert.False(result.Ok, result.Message);
            return result.Message;
        }

        public void Run(double seconds) => Sim.Tick(TimeSpan.FromSeconds(seconds));

        public void Until(Func<bool> done, int seconds)
        {
            for (var i = 0; i < seconds && !done(); i++) Run(1);
            Assert.True(done(), $"{seconds} 秒内没有发生；状态 {Ac.Status}，高度 {Ac.AltitudeFt:0}，消息 {string.Join(" | ", Said.TakeLast(4))}");
        }

        public double Right => Geo.CrossTrackNm(R36L.Threshold, Course, Ac.Position);
        public double Along => Geo.AlongTrackNm(R36L.Threshold, Course, Ac.Position);
    }

    [Theory]
    [InlineData("A320", "ELD", -1)]
    [InlineData("A320", "ERD", 1)]
    [InlineData("C172", "ELD", -1)]
    [InlineData("C172", "ERB", 1)]
    [InlineData("A320", "ELB", -1)]
    [InlineData("A320", "EF", 0)]
    [InlineData("C172", "ERC", 1)]
    [InlineData("AT76", "ELC", -1)]
    public void PatternEntriesLandOnTheRunway(string type, string entry, int side)
    {
        var r = new Rig(Plane(type) with { Position = At(-6, side * 6), AltitudeFt = 2000, SpeedKt = 120, HeadingTrue = Course });
        r.Ok($"{entry} 36L");
        Assert.Equal(LateralMode.Pattern, r.Ac.Lateral);
        r.Until(() => r.Ac.Phase == FlightPhase.Rollout, 1800);
        Assert.DoesNotContain(r.Said, m => m.Contains("复飞"));
        Assert.InRange(Math.Abs(r.Right), 0, 0.02);
        Assert.InRange(r.Along, 0, 0.5);
    }

    [Theory]
    [InlineData("A320", "CTOMLT", -1)]
    [InlineData("C172", "CTOMRT", 1)]
    public void ClosedTrafficTouchAndGoThenFullStop(string type, string takeoff, int side)
    {
        var r = new Rig(Parked(type: type));
        r.Ok(takeoff + " 36L");
        r.Until(() => r.Ac.Phase == FlightPhase.Airborne, 200);
        r.Ok("TG");
        r.Until(() => r.Ac.Status.Contains("三边"), 600);
        Assert.Equal(side, Math.Sign(r.Right));
        r.Until(() => r.Said.Any(m => m.Contains("触地复飞")), 900);
        r.Until(() => r.Ac.Status.Contains("二边"), 600);
        r.Ok("FS");
        r.Until(() => r.Ac.Phase == FlightPhase.Rollout, 1200);
        Assert.Equal((2, 2), (r.Sim.Landings, r.Sim.Takeoffs));
        r.Until(() => r.Sim.Aircraft.Count == 0, 120);
    }

    [Fact]
    public void StopAndGoWaitsForGo()
    {
        var r = new Rig(Plane("C172") with { Position = At(-5, 0), AltitudeFt = 1300, SpeedKt = 90, HeadingTrue = Course });
        r.Ok("EF 36L, SG");
        r.Until(() => r.Ac.Status == "停在跑道上", 600);
        r.Run(60);
        Assert.Equal(0, r.Ac.GroundSpeedKt);
        r.Ok("GO");
        r.Until(() => r.Ac.Phase == FlightPhase.Airborne, 60);
        r.Ok("SG 10");
        r.Until(() => r.Ac.Status == "停在跑道上", 1200);
        r.Until(() => r.Ac.Phase == FlightPhase.Airborne, 60);
    }

    [Fact]
    public void LowApproachStaysAirborneAndFliesAnotherLap()
    {
        var r = new Rig(Plane() with { Position = At(-10, 0), AltitudeFt = 2500, SpeedKt = 180, HeadingTrue = Course });
        r.Ok("CAPP 36L, LA, MRT");
        r.Until(() => r.Said.Any(m => m.Contains("低空通场")), 600);
        Assert.InRange(r.Ac.AltitudeFt, 250, 320);
        r.Until(() => r.Ac.Status.Contains("右三边"), 600);
        Assert.Equal(0, r.Sim.Landings);
    }

    [Fact]
    public void ExtendTurnBaseAnd270()
    {
        var r = new Rig(Plane() with { Position = At(3, -2.5), AltitudeFt = 1700, SpeedKt = 180, HeadingTrue = Course + 180 });
        r.Ok("ELD 36L");
        r.Until(() => r.Ac.Status.StartsWith("左三边"), 200);
        r.Bad("TB"); // 还没过入口
        r.Ok("EXT");
        r.Until(() => r.Along < -6, 400);
        Assert.StartsWith("左三边", r.Ac.Status);
        double turned = 0, last = r.Ac.HeadingTrue;
        r.Ok("M270, TB");
        for (var i = 0; i < 140; i++) { r.Run(1); turned += Geo.TurnDelta(last, r.Ac.HeadingTrue); last = r.Ac.HeadingTrue; if (turned > 260) break; }
        Assert.InRange(turned, 255, 285); // 向右转 270，而不是向左 90
        r.Until(() => r.Ac.Phase == FlightPhase.Rollout, 900);
    }

    [Fact]
    public void GoAroundInThePatternFliesAnotherLap()
    {
        var r = new Rig(Plane() with { Position = At(-5, 0), AltitudeFt = 1600, SpeedKt = 150, HeadingTrue = Course });
        r.Ok("EF 36L");
        r.Until(() => r.Ac.GlideslopeCaptured && r.Along > -1.5, 400);
        r.Ok("GA");
        r.Until(() => r.Ac.Status.StartsWith("左三边"), 600);
        r.Until(() => r.Ac.Phase == FlightPhase.Rollout, 600);
    }

    [Fact]
    public void ThreeSixtyKeepsThePath()
    {
        var r = new Rig(Plane() with { Route = "P1 P2" });
        double turned = 0, last = r.Ac.HeadingTrue;
        r.Ok("ML3 2");
        for (var i = 0; i < 700; i++) { r.Run(1); turned += Geo.TurnDelta(last, r.Ac.HeadingTrue); last = r.Ac.HeadingTrue; }
        Assert.InRange(turned, -722, -718);
        Assert.StartsWith("飞往", r.Ac.Status);
    }

    [Fact]
    public void STurnsThenLand()
    {
        var r = new Rig(Plane() with { Position = At(-14, 0), AltitudeFt = 3000, SpeedKt = 180, HeadingTrue = Course });
        r.Bad("MLS");
        r.Ok("CAPP 36L");
        r.Until(() => r.Ac.LocalizerCaptured, 60);
        r.Ok("MLS 2");
        double left = 0, right = 0;
        for (var i = 0; i < 900 && r.Ac.Phase != FlightPhase.Rollout; i++) { r.Run(1); left = Math.Min(left, r.Right); right = Math.Max(right, r.Right); }
        Assert.Equal(FlightPhase.Rollout, r.Ac.Phase);
        Assert.True(left < -0.25 && right > 0.25, $"{left:0.00}..{right:0.00}");
        Assert.InRange(Math.Abs(r.Right), 0, 0.03);
    }

    [Fact]
    public void JoinLocalizerDoesNotDescendUntilCleared()
    {
        var plane = Plane() with { Position = At(-18, 0), AltitudeFt = 3000, SpeedKt = 200, HeadingTrue = Course };
        var r = new Rig(plane);
        r.Ok("JFAC 36L");
        r.Until(() => r.Along > -11, 400);
        Assert.True(r.Ac.LocalizerCaptured);
        r.Ok("CAPP");
        r.Until(() => r.Ac.Phase == FlightPhase.Rollout, 600);

        r = new Rig(plane);
        r.Ok("JLOC I36L");
        r.Until(() => r.Said.Any(m => m.Contains("没有进近许可")), 900);
        Assert.Equal(3000, r.Ac.AltitudeFt, 1.0);
        Assert.Equal(LateralMode.Heading, r.Ac.Lateral);
    }

    [Theory]
    [InlineData("AT P1 FH 090", 90)]
    [InlineData("D P1 270", 270)]
    [InlineData("DEPART P1 030", 30)]
    public void HeadingAfterAFix(string command, double heading)
    {
        var r = new Rig(Plane() with { Route = "P1 P2" });
        r.Ok(command);
        Assert.Equal(1, r.Ac.PendingCommands);
        r.Until(() => r.Ac.AssignedHeadingMag is not null, 600);
        Assert.Equal(heading, r.Ac.AssignedHeadingMag);
        Assert.InRange(Geo.DistanceNm(r.Ac.Position, new(39.0, 116.0)), 0, 3);
        Assert.Equal(0, r.Ac.PendingCommands);
    }

    [Fact]
    public void AltitudeSpeedAndTimeConditions()
    {
        var r = new Rig(Plane() with { Route = "P1 P2" });
        r.Ok("DM 50, SPD 250, AT 6000 SPD 220, AT 230 FH 010, WAIT 5 SAY 一, 二");
        Assert.Contains("到 6000 FT", r.Ok("SHOWAT"));
        r.Run(6);
        Assert.Contains("一, 二", r.Said);
        r.Until(() => r.Ac.AssignedIasKt == 220, 400);
        Assert.Equal(6000, r.Ac.AltitudeFt, 25.0);
        Assert.Null(r.Ac.AssignedHeadingMag);
        r.Until(() => r.Ac.AssignedHeadingMag == 10, 200);
        Assert.Equal(230, r.Ac.IasKt, 2.0);

        r.Ok("WAIT 5 FH 200, AT 4000 SQ 2101");
        r.Ok("DELAT");
        r.Run(10);
        Assert.Equal((10, 0), (r.Ac.AssignedHeadingMag, r.Ac.PendingCommands));
        r.Bad("AT NOPE FH 030");
        r.Bad("AT 4000 FH 999");
        r.Bad("AT 4000 PAUSE");
        r.Bad("AT 4000");
    }

    [Fact]
    public void CrossesFixAtAltitudeAndSpeed()
    {
        var r = new Rig(Plane() with { AltitudeFt = 17000, Route = "P1 P2 P3" });
        r.Ok("CFIX P2 80 230");
        r.Run(60);
        Assert.Equal(17000, r.Ac.AltitudeFt, 1.0); // 还早，先不下降
        r.Until(() => r.Ac.RouteIndex == 2, 1500);
        Assert.Equal(8000, r.Ac.AltitudeFt, 100.0);
        Assert.Equal(230, r.Ac.IasKt, 5.0);
        Assert.DoesNotContain(r.Said, m => m.Contains("没能达到"));

        r = new Rig(Plane() with { Route = "P1 P2 P3" });
        r.Ok("CFIX P2 60");
        r.Ok("CM 110"); // 新高度取消过点限制
        r.Until(() => r.Ac.RouteIndex == 2, 1500);
        Assert.Equal(11000, r.Ac.AltitudeFt, 1.0);
        r.Bad("CFIX P1 60");
    }

    [Fact]
    public void SpeedUntilFixAndExpediteUntilAltitude()
    {
        var r = new Rig(Plane() with { Route = "P1 P2" });
        r.Ok("SPD 210 P1, CM 150, EXP 120");
        r.Until(() => r.Ac.AltitudeFt > 11900, 400);
        r.Run(5);
        Assert.False(r.Ac.Expedite);
        r.Until(() => r.Ac.RouteIndex == 1, 600);
        r.Run(1);
        Assert.Null(r.Ac.AssignedIasKt);
        r.Ok("SPD 210 P2");
        r.Ok("SPD 0");
        Assert.Equal((null, 0), (r.Ac.AssignedIasKt, r.Ac.PendingCommands));
    }

    [Fact]
    public void HoldWithCourseAndLegLength()
    {
        var r = new Rig(Plane() with { Route = "P1 P2" });
        r.Ok("HOLD P1 180 8 LEFT");
        r.Until(() => r.Ac.Status.StartsWith("左等待"), 600);
        r.Run(600);
        double furthest = 0, north = 0;
        for (var i = 0; i < 900; i++)
        {
            r.Run(1);
            furthest = Math.Max(furthest, Geo.DistanceNm(r.Ac.Position, new(39.0, 116.0)));
            north = Math.Max(north, (r.Ac.Position.Lat - 39.0) * 60);
        }
        Assert.InRange(furthest, 8, 13);
        Assert.True(north > 6); // 入航 180（磁），等待区在北侧
    }

    [Fact]
    public void JoinsArrivalFromTheRoute()
    {
        var r = new Rig(Plane() with { Route = "P1" });
        r.Bad("JARR ARR1A");
        r.Bad("JARR NOPE");
        r.Ok("DCT P2, JARR ARR1A 36L");
        Assert.Equal(["P2", "P3", "P4"], r.Ac.Route.Skip(r.Ac.RouteIndex).Select(l => l.Name));
    }

    [Fact]
    public void TaxiHoldsShortThenLinesUpAndDeparts()
    {
        var r = new Rig(Parked());
        r.Ok("PUSH");
        r.Until(() => r.Said.Any(m => m.Contains("推出完成")), 120);
        r.Ok("RWY 36L TAXI");
        r.Until(() => r.Ac.Status == "跑道 36L 外等待", 300);
        r.Run(30);
        Assert.InRange(r.Right, 0.02, 0.06);
        Assert.Contains("LUAW", r.Bad("RES"));
        r.Ok("PH");
        r.Until(() => r.Said.Any(m => m.Contains("已进跑道")), 200);
        r.Run(30);
        Assert.Equal(0, r.Ac.GroundSpeedKt);
        r.Ok("CTO 270 59");
        Assert.Equal(FlightPhase.Takeoff, r.Ac.Phase);
        r.Ok("CTOC");
        r.Run(20);
        Assert.Equal(0, r.Ac.GroundSpeedKt);
        r.Ok("CTO 270 59");
        r.Until(() => r.Ac.AltitudeFt > 5890, 400);
        Assert.Equal(270, r.Sim.ToMagnetic(r.Ac.HeadingTrue), 1.0);
    }

    [Fact]
    public void HoldsShortOfACrossingRunwayUntilCleared()
    {
        var r = new Rig(Parked(0.8, 0.3));
        r.Sim.SetNav(new NavDatabase { Points = [new("W", At(0.8, -0.3), NavKind.Fix)] });
        r.Ok("TAXI W HS 36L");
        r.Run(300);
        Assert.Equal("跑道 36L 外等待", r.Ac.Status);
        Assert.InRange(r.Right, 0.02, 0.06);
        r.Ok("CROSS 36L");
        r.Until(() => r.Right < -0.29, 300);
        Assert.Contains("没有滑行道数据", r.Bad("TAXI K C 36L"));
        Assert.Contains("没有滑行道数据", r.Bad("HS K"));
    }

    [Fact]
    public void GivesWay()
    {
        var r = new Rig(Parked(0, 0.5));
        var other = r.Sim.Add(Parked(0.2, 0.35) with { Callsign = "CES9", HeadingTrue = Course + 180 });
        r.Sim.SetNav(new NavDatabase { Points = [new("S", At(-0.4, 0.35), NavKind.Fix)] });
        r.Ok("TAXI 36L, GIVEWAY CES9");
        r.Run(20);
        Assert.Equal((0, "让 CES9 先行"), (r.Ac.GroundSpeedKt, r.Ac.Status));
        Assert.True(r.Sim.Execute(other, "TAXI S").Ok);
        r.Until(() => r.Ac.GroundSpeedKt > 5, 200);
    }

    [Fact]
    public void ClassicAddForms()
    {
        var r = new Rig(Plane());
        r.Ok("ADD I L J 36L 10 *CES, ADD V S P -270 15 2500 C172, ADD I H J 36L B77W");
        var (final, vfr, lined) = (r.Sim.Aircraft[1], r.Sim.Aircraft[2], r.Sim.Aircraft[3]);
        Assert.StartsWith("CES", final.Callsign);
        Assert.Equal(("C172", "V", 2500), (vfr.Type, vfr.Plan.Rules, vfr.AltitudeFt));
        Assert.Equal(15, Geo.DistanceNm(vfr.Position, R36L.Threshold), 0.1);
        Assert.Equal(("B77W", FlightPhase.Parked), (lined.Type, lined.Phase));
        Assert.True(r.Sim.Execute(lined, "CTO").Ok);
        for (var i = 0; i < 700 && final.Phase != FlightPhase.Rollout; i++) r.Run(1);
        Assert.Equal(FlightPhase.Rollout, final.Phase);
        Assert.Contains("停机位", r.Bad("ADD V S P @GA1"));
        r.Bad("ADD I S H 36L");
        r.Bad("ADD I L J 09 10");
    }

    [Fact]
    public void FlightPlanAndTransponderAll()
    {
        var r = new Rig(Parked());
        r.Ok("FP B738 220 ZBAA P1 P2 ZSSS, REMARKS NO SID, FIRST DAY");
        Assert.Equal(("B738", "22000", "ZBAA", "ZSSS", "P1 P2", "NO SID, FIRST DAY"),
            (r.Ac.Type, r.Ac.Plan.CruiseAltitude, r.Ac.Plan.Departure, r.Ac.Plan.Destination, r.Ac.Plan.Route, r.Ac.Plan.Remarks));
        Assert.Equal(["P1", "P2"], r.Ac.Route.Select(l => l.Name));
        r.Ok("SSALL");
        Assert.Equal(TransponderMode.Standby, r.Ac.Transponder);
        r.Ok("SQID 2101, SNALL, RANDSQ");
        Assert.Matches("^[0-7]{4}$", r.Ac.Squawk);
        Assert.NotEqual("2101", r.Ac.Squawk);
        r.Ok("UNPAUSE, SIMRATE 4, OPS, APPS");
        Assert.Equal(4, r.Sim.Rate);
    }

    [Theory]
    [InlineData("JAWY V139")]
    [InlineData("HO B1D")]
    [InlineData("EXIT C")]
    [InlineData("CTOPP")]
    public void UnsupportedCommandsSayWhy(string command) => Assert.Contains("不支持：", new Rig(Plane()).Bad(command));

    [Fact]
    public void DirectThenCrossInOneLine()
    {
        var r = new Rig(Plane() with { Route = "P1" });
        r.Ok("DCT P2, CFIX P2 60, AT P2 FH 090");
        r.Until(() => r.Ac.AssignedHeadingMag == 90, 1200);
        Assert.Equal(6000, r.Ac.AltitudeFt, 100.0);
    }

    [Fact]
    public void InstantChanges()
    {
        var r = new Rig(Plane());
        r.Ok("CMN 50, FHN 180, SLN 220");
        Assert.Equal((5000, 220), (r.Ac.AltitudeFt, r.Ac.IasKt));
        Assert.Equal(173, r.Ac.HeadingTrue, 0.1);
    }
}
