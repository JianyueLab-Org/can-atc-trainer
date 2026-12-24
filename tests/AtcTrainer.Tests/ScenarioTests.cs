using System.Text;
using System.Text.Json;
using AtcTrainer.Core;
using AtcTrainer.Core.Nav;
using AtcTrainer.Core.Scenarios;
using AtcTrainer.Core.Sim;
using Xunit.Abstractions;

namespace AtcTrainer.Tests;

public class ScenarioTests(ITestOutputHelper output)
{
    private const string Sample = """
        ; 头部注释
        PSEUDOPILOT:ALL
        AIRPORT_ALT:115.1
        ILS36L:40.0734377:116.5741914:40.1020779:116.5696804
        ILS09:35.0:-90.0:90.0
        FOO:BAR
        PSEUDOPILOT:ALL
        CONTROLLER:ZBAA_TWR:118.100
        PERFAC:A320
        PERFLINE:030:200:210:170:000:000:000:2500:1200
        PERFLINE:350:000:000:000:078:078:076:1200:2600

        PSEUDOPILOT:ZBAA_1
        @N:CCA1:0001:1:N038.33.45.099:E115.36.42.600:17700:250:640:0
        $FPCCA1:*A:I:H/B772/L:420:ZGGG:0122::41100:ZBAA:00:00:0:0::/v/:DUGEB AA444
        SIMDATA:CCA1:*:*:25:1:0.010
        $ROUTE:DUGEB AA444 ZBAA ILS36L
        START:9.5
        IASVARIATION:250
        DELAY:1:2
        REQALT::17700
        INITIALPSEUDOPILOT:ZBAA_APP

        PSEUDOPILOT:ALL
        @S:N27PL:0001:1:35.0543820:-89.9837392:550:0:-4:0
        SIMDATA:N27PL:C172:*:25:1:0.010:0.0
        DELAY:0:0
        """;

    [Fact]
    public void ParsesEveryField()
    {
        var s = EuroScopeScenario.Parse(Sample, "x");
        Assert.Equal(115.1, s.AirportElevationFt);
        Assert.Equal(["; 头部注释", "FOO:BAR"], s.HeaderExtraLines);
        Assert.Contains("FOO:BAR", Assert.Single(s.Warnings));
        Assert.Equal("ZBAA_TWR", s.Controllers.Single().Callsign);
        Assert.Equal(0.78, s.Performance.Single().Rows[1].ClimbMach, 6);
        Assert.Equal(90, s.Runways[1].HeadingTrue, 0);
        Assert.InRange(s.Runways[1].LengthNm, 1.5, 1.7);

        var a = s.Aircraft[0];
        Assert.Equal("B772", a.Type);
        Assert.Equal(56.25, a.HeadingTrue);
        Assert.Equal((17700, 250, 9.5, 1, 2), (a.AltitudeFt, a.SpeedKt, a.StartMinutes, a.DelayMin, a.DelayMax));
        Assert.Equal("DUGEB AA444 ZBAA ILS36L", a.Route);
        Assert.Equal("ZBAA_APP", a.InitialPseudoPilot);
        Assert.Equal("DUGEB AA444", a.Plan!.Route);
        Assert.Equal(["PSEUDOPILOT:ZBAA_1", "SIMDATA:CCA1:*:*:25:1:0.010", "IASVARIATION:250"], a.ExtraLines);

        var b = s.Aircraft[1];
        Assert.Equal(("C172", TransponderMode.Standby), (b.Type, b.Transponder));
        Assert.InRange(b.HeadingTrue, 359, 360);
        Assert.Null(b.Plan);
        Assert.Null(b.RequestedAltitudeFt);
    }

    [Fact]
    public void WriteThenParseIsEquivalent() => AssertRoundTrip(EuroScopeScenario.Parse(Sample, "x"));

    [Fact]
    public void AircraftCreatedInCodeKeepsItsType()
    {
        var s = new Scenario { Aircraft = [new ScenarioAircraft { Callsign = "NEW1", Type = "C172", Position = new(40, 116), HeadingTrue = 359.99 }] };
        var again = EuroScopeScenario.Parse(EuroScopeScenario.Write(s));
        Assert.Equal("C172", again.Aircraft.Single().Type);
        Assert.Equal(0, again.Aircraft.Single().HeadingTrue);
    }

    [Theory]
    [InlineData("")]
    [InlineData("KMEM,KATL,KCLT")]
    [InlineData("public\t3.2.13.0\thttps://www.euroscope.hu/\nplug-in\t1.0")]
    public void NotAScenario(string text)
    {
        var s = EuroScopeScenario.Parse(text);
        Assert.Empty(s.Aircraft);
        Assert.Contains("不是 EuroScope 剧本", Assert.Single(s.Warnings));
    }

    [Fact]
    public void BadLinesAreReportedNotThrown()
    {
        var s = EuroScopeScenario.Parse("""
            @N
            @N:BAD:0001:1:xx:yy:100:0:0:0
            $ROUTE:A B
            PSEUDOPILOT:ALL
            $ROUTE:LOST
            @N:AAA1:0001:1:40.0:116.0:1000:0:0:0
            $FPZZZ9:*A:I:A320:420:ZBAA:0:0:0:ZSSS
            START:abc
            START:-5
            REQALT:AVBOX:5000
            ILS1
            PERFLINE:1:2
            @N:AAA1:0001:1:41.0:116.0:1000:0:99999999999999999999:0
            """);
        Assert.Equal(2, s.Aircraft.Count);
        Assert.Equal(0, s.Aircraft[0].StartMinutes);
        Assert.Contains("REQALT:AVBOX:5000", s.Aircraft[0].ExtraLines);
        Assert.Contains(s.Warnings, w => w.Contains("重复"));
        Assert.Contains(s.Warnings, w => w.Contains("LOST"));
        Assert.Contains(s.Warnings, w => w.Contains("ZZZ9"));
        Assert.Equal(10, s.Warnings.Count);
    }

    [Fact]
    public void ReadsGbkAndSavesUtf8()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, Encoding.GetEncoding("GB18030").GetBytes(Sample));
            var s = EuroScopeScenario.Load(path);
            Assert.Equal("; 头部注释", s.HeaderExtraLines[0]);
            EuroScopeScenario.Save(s, path);
            Assert.Equal("; 头部注释", EuroScopeScenario.Load(path).HeaderExtraLines[0]);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void DemoScenarioIsCleanAndMatchesSector()
    {
        var s = EuroScopeScenario.Load(Path.Combine(AppContext.BaseDirectory, "samples", "ZBAA_DEMO.txt"));
        Assert.Empty(s.Warnings);
        Assert.Equal(7, s.Aircraft.Count);
        Assert.All(s.Runways, r => Assert.Equal("ZBAA", r.Airport));
        AssertRoundTrip(s);

        var sector = Path.Combine(RealFiles.Sectors, "ZBPE", "ZBPE.sct");
        if (!File.Exists(sector)) return;
        var nav = NavDatabase.Load(sector);
        foreach (var a in s.Aircraft)
        {
            foreach (var name in a.Route.Split(' ').Where(n => !n.StartsWith("ILS")))
                Assert.True(nav.Find(name, a.Position) is not null, $"{a.Callsign}: {name}");
            if (a.SpeedKt > 0) // 空中的机机头应对着第一个点
                Assert.InRange(Math.Abs(Geo.TurnDelta(a.HeadingTrue, Geo.BearingTrue(a.Position, nav.Find(a.Route.Split(' ')[0], a.Position)!.Position))), 0, 3);
        }
    }

    [Fact]
    public void RealScenarios()
    {
        if (!Directory.Exists(RealFiles.Scenarios)) return;
        foreach (var path in Directory.GetFiles(RealFiles.Scenarios, "*.txt"))
        {
            var s = EuroScopeScenario.Load(path);
            var expected = File.ReadLines(path).Count(l => l.StartsWith('@'));
            output.WriteLine($"{Path.GetFileName(path)}: {s.Aircraft.Count} 架, 跑道 {s.Runways.Count} ({s.Runways.FirstOrDefault()?.Airport}), 性能表 {s.Performance.Count}, 警告 {s.Warnings.Count}");
            foreach (var w in s.Warnings.Take(5)) output.WriteLine("  " + w);
            Assert.Equal(expected, s.Aircraft.Count);
            if (expected == 0) Assert.Contains("不是 EuroScope 剧本", Assert.Single(s.Warnings));
            else AssertRoundTrip(s);
        }
    }

    private static void AssertRoundTrip(Scenario s)
    {
        var text = EuroScopeScenario.Write(s);
        var again = EuroScopeScenario.Parse(text, s.Name);
        Assert.Equal(text, EuroScopeScenario.Write(again));
        Assert.Equal(Flat(s), Flat(again));
        for (var i = 0; i < s.Aircraft.Count; i++)
            Assert.True(Geo.DistanceNm(s.Aircraft[i].Position, again.Aircraft[i].Position) < 0.0001);

        // 坐标单独比，其余逐字段比
        static string Flat(Scenario x) => JsonSerializer.Serialize(new
        {
            x.Name, x.AirportElevationFt, x.Controllers, x.Performance, x.HeaderExtraLines,
            Runways = x.Runways.Select(r => (r.Airport + r.Id + r.Threshold.Lat.ToString("F6") + r.End.Lon.ToString("F6"))),
            Aircraft = x.Aircraft.Select(a => a with { Position = default })
        });
    }
}
