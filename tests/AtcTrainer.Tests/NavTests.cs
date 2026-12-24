using System.Diagnostics;
using AtcTrainer.Core;
using AtcTrainer.Core.Nav;
using Xunit.Abstractions;

namespace AtcTrainer.Tests;

public class NavTests(ITestOutputHelper output)
{
    private const string Sct = """
        #define LINE 255
        [INFO]
        Demo
        X_CTR
        ZBAA
        N040.00.00.000
        E116.00.00.000
        60
        45
        6.3
        1
        [VOR]
        AAA 117.30 N040.30.00.000 E116.00.00.000 ; 注释
        [NDB]
        BB 520.00 N041.00.00.000 E116.00.00.000
        [FIXES]
        DUP N040.00.00.000 E116.00.00.000
        DUP N050.00.00.000 E116.00.00.000
        BROKEN N0xx E116
        [AIRPORT]
        ZBAA 000.000 N040.04.23.999 E116.35.53.999 D
        [RUNWAY]
        01 19 001 181 N040.03.32.090 E116.37.03.569 N040.05.34.361 E116.36.44.330 ZBAA Capital
        [ARTCC]
        ZBPE FIR N032.13.42.600 E113.50.38.760 N032.19.46.200 E113.36.54.720
        [HIGH AIRWAY]
        W1 AAA AAA DUP DUP
        [GEO]
        N040.00.00.000 E116.00.00.000 N040.01.00.000 E116.00.00.000 LINE
        [REGIONS]
        LINE N040.00.00.000 E116.00.00.000
        """;

    private const string Ese = "[POSITIONS]\nA:B:C\n[SIDSSTARS]\nSTAR:ZBAA:01:DEMO1:AAA DUP\nSID:ZBAA:01:RV:\n";

    [Fact]
    public void ParsesAllSections()
    {
        var nav = NavDatabase.Parse(Sct, Ese);
        Assert.Equal(5, nav.Points.Count);
        Assert.Equal(["ARTCC", "HIGH AIRWAY", "GEO"], nav.Layers);
        Assert.Equal(3, nav.Lines.Count);
        Assert.Equal(40, nav.Lines[1].To.Lat, 6); // 重名点取离得近的
        Assert.Contains("BROKEN", Assert.Single(nav.Warnings));
        Assert.Equal(["AAA", "DUP"], nav.Procedures[0].Points);
        Assert.Empty(nav.Procedures[1].Points);
        Assert.Equal(50, nav.Find("dup", new(49, 116))!.Position.Lat, 6);
        Assert.Null(nav.Find("NONE", default));
        Assert.NotNull(nav.FindRunway("ZBAA", "1", default));
        Assert.NotNull(nav.FindRunway("", "19", default));
        Assert.Null(nav.FindRunway("ZSSS", "01", default));
    }

    [Fact]
    public void VariationMatchesRunwayGeometry()
    {
        var nav = NavDatabase.Parse(Sct);
        Assert.Equal(-6.3, nav.MagneticVariation, 3);
        var magnetic = nav.FindRunway("ZBAA", "01", default)!.HeadingTrue - nav.MagneticVariation;
        Assert.InRange(Math.Abs(Geo.TurnDelta(magnetic, 1)), 0, 3);
    }

    [Theory]
    [InlineData("N040.04.23.999", "E116.35.53.999", 40.0733331, 116.5983331)]
    [InlineData("S01.30.00.000", "W090.57.13.300", -1.5, -90.9536944)]
    [InlineData("35.0543820", "-89.9837392", 35.054382, -89.9837392)]
    public void ParsesCoordinates(string lat, string lon, double a, double b)
    {
        Assert.True(Coordinates.TryParse(lat, lon, out var p));
        Assert.Equal(a, p.Lat, 6);
        Assert.Equal(b, p.Lon, 6);
        Assert.True(Coordinates.TryParse(Coordinates.FormatLat(p.Lat), Coordinates.FormatLon(p.Lon), out var again));
        Assert.Equal(p.Lat, again.Lat, 6);
        Assert.Equal(p.Lon, again.Lon, 6);
    }

    [Theory]
    [InlineData("N091.00.00.000", "E000.00.00.000")]
    [InlineData("N040.60.00.000", "E000.00.00.000")]
    [InlineData("ABC", "ABC")]
    [InlineData("", "")]
    public void RejectsBadCoordinates(string lat, string lon) => Assert.False(Coordinates.TryParse(lat, lon, out _));

    [Fact]
    public void RealSectorsLoadWithSaneVariation()
    {
        if (!Directory.Exists(RealFiles.Sectors)) return;
        foreach (var path in Directory.GetFiles(RealFiles.Sectors, "*.sct", SearchOption.AllDirectories))
        {
            var clock = Stopwatch.StartNew();
            var nav = NavDatabase.Load(path);
            var ms = clock.ElapsedMilliseconds;
            // 每条跑道：真向 − 磁差 应接近跑道号
            var errors = nav.Runways.Select(r => Math.Abs(Geo.TurnDelta(r.HeadingTrue - nav.MagneticVariation,
                int.Parse(new string(r.Id.TakeWhile(char.IsDigit).ToArray())) * 10))).Order().ToList();
            output.WriteLine($"{nav.Name}: {ms} ms, 点 {nav.Points.Count}, 跑道 {nav.Runways.Count}, 线 {nav.Lines.Count}, 程序 {nav.Procedures.Count}, " +
                             $"磁差 {nav.MagneticVariation}, 跑道号误差中位数 {errors[errors.Count / 2]:F1}, 警告 {nav.Warnings.Count}");
            foreach (var w in nav.Warnings.Take(3)) output.WriteLine("  " + w);
            Assert.True(errors[errors.Count / 2] < 5);
            Assert.NotEmpty(nav.Procedures);
        }
    }
}

internal static class RealFiles
{
    public const string Sectors = @"G:\can\can-es-sector\PRC";
    public const string Scenarios = @"G:\atctrainer";
}
