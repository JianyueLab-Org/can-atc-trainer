using AtcTrainer.Core;
using AtcTrainer.Core.Nav;
using AtcTrainer.Core.Scenarios;
using AtcTrainer.Core.Sim;

namespace AtcTrainer.Tests;

/// <summary>自动下高、减速、进近，以及下降率和初速。</summary>
public sealed class AutomationTests
{
    private const double Elevation = 100;
    private static readonly LatLon Threshold = new(40, 116);
    private static readonly Runway North = new("ZZZZ", "36", Threshold, Geo.Destination(Threshold, 0, 2));

    private static LatLon South(double nm) => Geo.Destination(Threshold, 180, nm);

    private static (SimEngine Sim, Aircraft Aircraft) Arrival(double altitude = 24000, double speed = 400, string route = "P60 P40 P15", ProcedureAltitude? at40 = null)
    {
        var sim = new SimEngine { UseReactionDelay = false };
        sim.SetNav(new NavDatabase { Points = [.. new[] { 60, 40, 15 }.Select(n => new NavPoint($"P{n}", South(n), NavKind.Fix))] });
        sim.Load(new Scenario
        {
            AirportElevationFt = Elevation, Runways = [North],
            Aircraft = [new ScenarioAircraft { Callsign = "CCA1", Type = "A320", Position = South(100), AltitudeFt = altitude, SpeedKt = speed, HeadingTrue = 0,
                Plan = new FlightPlan { Departure = "YYYY", Destination = "ZZZZ" }, Route = route }]
        });
        var ac = sim.Aircraft[0];
        if (at40 is { } limit)
        {
            var i = ac.Route.FindIndex(l => l.Name == "P40");
            ac.Route[i] = ac.Route[i] with { Altitude = limit };
        }
        sim.Paused = false;
        return (sim, ac);
    }

    private static void Until(SimEngine sim, Func<bool> done, double minutes = 40)
    {
        for (var i = 0; i < minutes * 60 && !done(); i++) sim.Tick(TimeSpan.FromSeconds(1));
        Assert.True(done(), "没有在时限内达到");
    }

    private static double Out(Aircraft a) => Geo.DistanceNm(a.Position, Threshold);

    [Fact]
    public void AutoFliesTheWholeArrivalAndLands()
    {
        var (sim, ac) = Arrival();
        Assert.True(sim.Execute(ac, "AUTO").Ok);
        Assert.True(sim.Execute(ac, "AAP 36").Ok);
        var messages = new List<string>();
        sim.PilotMessage += (_, t) => messages.Add(t);
        Assert.Equal(24000, ac.AssignedAltitudeFt); // 还没到下降点
        Until(sim, () => ac.AltitudeFt < 23900);
        Assert.InRange(Out(ac), 70, 90);
        Until(sim, () => Out(ac) < 12);
        Assert.InRange(ac.AltitudeFt, 3000, 3900);
        Assert.InRange(ac.IasKt, 170, 215);
        Until(sim, () => sim.Landings == 1);
        Assert.DoesNotContain(messages, m => m.Contains("复飞") || m.Contains("高于"));
    }

    [Theory]
    [InlineData('+', 15000)]
    [InlineData('-', 9000)]
    [InlineData('=', 12000)]
    public void AutoDescentHonoursProcedureAltitudes(char kind, double feet)
    {
        var (sim, ac) = Arrival(at40: new ProcedureAltitude(feet, kind));
        Assert.True(sim.Execute(ac, "AD").Ok);
        Until(sim, () => ac.RouteIndex == 2);
        if (kind != '-') Assert.True(ac.AltitudeFt >= feet - 50, $"{ac.AltitudeFt:0}");
        if (kind != '+') Assert.True(ac.AltitudeFt <= feet + 300, $"{ac.AltitudeFt:0}");
        Until(sim, () => ac.AltitudeFt < 3250);
    }

    // 从跑道另一侧绕回来，最后一点在五边上：要在下滑道之前切上航向道
    [Fact]
    public void JoinsTheLocalizerBeforeALateFinalFix()
    {
        var sim = new SimEngine { UseReactionDelay = false };
        sim.SetNav(new NavDatabase { Points = [new("BASE", Geo.Destination(South(24), 90, 0.4), NavKind.Fix), new("FAF", South(6), NavKind.Fix)] });
        sim.Load(new Scenario { AirportElevationFt = Elevation, Runways = [North], Aircraft = [new ScenarioAircraft { Callsign = "CCA1", Type = "A333",
            Position = Geo.Destination(Threshold, 30, 40), AltitudeFt = 12800, HeadingTrue = 200, Plan = new FlightPlan { Destination = "ZZZZ" }, Route = "BASE FAF ILS36" }] });
        sim.Paused = false;
        var ac = sim.Aircraft[0];
        sim.Execute(ac, "AUTO");
        Until(sim, () => ac.LocalizerCaptured);
        Assert.True(Out(ac) > 11, $"{Out(ac):0.0}");
        Until(sim, () => sim.Landings == 1);
    }

    [Fact]
    public void AltitudeOrderTakesOverFromAutoDescent()
    {
        var (sim, ac) = Arrival();
        sim.Execute(ac, "AD");
        Until(sim, () => ac.AltitudeFt < 20000);
        Assert.True(sim.Execute(ac, "D 180").Ok);
        Assert.Null(ac.AutoDescendFt);
        Until(sim, () => ac.AltitudeFt == 18000);
        for (var i = 0; i < 120; i++) sim.Tick(TimeSpan.FromSeconds(1));
        Assert.Equal(18000, ac.AltitudeFt);
    }

    [Fact]
    public void AutoDescentNeverClimbsAndCanBeSwitchedOff()
    {
        var (sim, ac) = Arrival(5000, 250);
        sim.Execute(ac, "AD");
        for (var i = 0; i < 300; i++) { sim.Tick(TimeSpan.FromSeconds(1)); Assert.True(ac.AltitudeFt <= 5001); }
        Assert.Equal(5000, ac.AltitudeFt);
        Assert.True(sim.Execute(ac, "AD OFF").Ok);
        Assert.Null(ac.AutoDescendFt);
    }

    [Fact]
    public void AutoAllOnlyTouchesArrivals()
    {
        var (sim, ac) = Arrival();
        var leaving = sim.Add(new ScenarioAircraft { Callsign = "CCA2", Type = "A320", Position = South(20), AltitudeFt = 9000, SpeedKt = 280, HeadingTrue = 180,
            Plan = new FlightPlan { Departure = "ZZZZ", Destination = "YYYY" } });
        Assert.True(sim.Execute(null, "AUTOALL").Ok);
        Assert.NotNull(ac.AutoDescendFt);
        Assert.Null(leaving.AutoDescendFt);
        Assert.True(sim.Execute(null, "AUTOALL OFF").Ok);
        Assert.False(ac.AutoSpeed);
    }

    [Fact]
    public void NormalDescentIsNotSteeperThanThreeDegrees()
    {
        var (sim, ac) = Arrival(9800, 280);
        sim.Execute(ac, "D 40");
        var start = Out(ac);
        Until(sim, () => ac.AltitudeFt < 4100);
        Assert.InRange((9800 - 4100) / (start - Out(ac)), 230, 325);
    }

    [Fact]
    public void ScenarioSpeedIsKept()
    {
        var (sim, ac) = Arrival(17700, 260);
        for (var i = 0; i < 300; i++) sim.Tick(TimeSpan.FromSeconds(1));
        Assert.InRange(ac.GroundSpeedKt, 250, 270);
    }

    [Fact]
    public void LoadingAScenarioGoesBackToRealTime()
    {
        var (sim, _) = Arrival();
        sim.Execute(null, "RATE 8");
        sim.Load(sim.Scenario);
        Assert.Equal(1, sim.Rate);
    }

    private static void Run(SimEngine sim, int seconds) { for (var i = 0; i < seconds; i++) sim.Tick(TimeSpan.FromSeconds(1)); }

    [Fact]
    public void DescendViaStopsAnEarlierLowerDescent()
    {
        var (sim, ac) = Arrival(20000, 400, at40: new ProcedureAltitude(12000, '+'));
        sim.Execute(ac, "D 3000FT");
        Run(sim, 60);
        Assert.True(sim.Execute(ac, "DVIA").Ok);
        while (ac.RouteIndex < 2) { Run(sim, 1); Assert.True(ac.AltitudeFt > 11900, $"{ac.AltitudeFt:0}"); }
        Assert.InRange(ac.AltitudeFt, 11900, 12300);
    }

    [Theory]
    [InlineData("WAIT 30 D 180", 18000)]
    [InlineData("WAIT 30 WAIT 5 S 230", 230)]
    public void PendingOrdersKeepTheUnitsTheyWereGivenIn(string order, double expected)
    {
        var (sim, ac) = Arrival();
        Assert.True(sim.Execute(ac, order).Ok);
        sim.Units = new MetricUnits.MetresKmh();
        Run(sim, 40);
        Assert.Equal(expected, order.Contains('S') ? ac.AssignedIasKt!.Value : ac.AssignedAltitudeFt);
        Assert.Equal("m-kmh", sim.Units.Id);
    }

    [Fact]
    public void CrossingSpeedDoesNotDisableAutoSpeed()
    {
        var (sim, ac) = Arrival();
        sim.Execute(ac, "AUTO");
        Assert.True(sim.Execute(ac, "CFIX P40 120 240").Ok);
        Until(sim, () => ac.RouteIndex == 2);
        Assert.InRange(ac.IasKt, 225, 245);
        Assert.InRange(ac.AltitudeFt, 11900, 12300);
        Assert.Null(ac.AssignedIasKt);
        Until(sim, () => Out(ac) < 14);
        Assert.InRange(ac.IasKt, 170, 215);
    }

    [Fact]
    public void ClimbViaLimitDoesNotOutliveItsRoute()
    {
        var (sim, ac) = Arrival(5000, 250, at40: new ProcedureAltitude(9000, '-'));
        Assert.True(sim.Execute(ac, "CVIA 200").Ok);
        sim.Execute(ac, "FH 020");
        sim.Execute(ac, "DCT P40");
        Assert.True(sim.Execute(ac, "CFIX P40 50").Ok);
        Until(sim, () => ac.RouteIndex == 2);
        Run(sim, 60);
        Assert.Equal(5000, ac.AssignedAltitudeFt);
    }

    [Fact]
    public void ClimbViaLevelsThenContinues()
    {
        var (sim, ac) = Arrival(5000, 250, at40: new ProcedureAltitude(9000, '-'));
        sim.Execute(ac, "CVIA 200");
        while (ac.RouteIndex < 2) { Run(sim, 1); Assert.True(ac.AltitudeFt <= 9001); }
        Until(sim, () => ac.AltitudeFt > 15000);
    }

    [Fact]
    public void AutoDescentLevelsOffInAHold()
    {
        var (sim, ac) = Arrival();
        sim.Execute(ac, "AD");
        Until(sim, () => ac.AltitudeFt < 20000);
        Assert.True(sim.Execute(ac, "HOLD P60").Ok);
        Run(sim, 90);
        var level = ac.AltitudeFt;
        Assert.InRange(level, 19000, 20000);
        Run(sim, 300);
        Assert.Equal(level, ac.AltitudeFt);
        Assert.True(sim.Execute(ac, "RR").Ok);
        Until(sim, () => ac.AltitudeFt < 10000); // 离开等待后接着自动下
    }
}
