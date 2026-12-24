using AtcTrainer.Core;
using AtcTrainer.Core.Nav;

namespace AtcTrainer.Tests;

/// <summary>管制客户端的 NavData 和配置包，用自造的小数据。</summary>
public sealed class ControllerDataTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "atc-nav-" + Guid.NewGuid().ToString("N"));
    private string NavPath => Path.Combine(_root, "Files", "NavData");

    private static string Fix(string name, double lat, double lon) => FormattableString.Invariant($"{name,-10}{name,-40}{lat,-13:0.000000}{lon,-14:0.000000}EEU");
    private static string Star(string procedure, string fix, string altitude, string runway, double lat, double lon) =>
        FormattableString.Invariant($"{procedure,-16}{fix,-22}{altitude,-7}{runway,-13}{lat,-12:0.000000}{lon,-13:0.000000}");

    public ControllerDataTests()
    {
        Directory.CreateDirectory(NavPath);
        void Put(string file, params string[] lines) => File.WriteAllLines(Path.Combine(NavPath, file), [";header", .. lines]);
        Put("ints.txt", Fix("AAA", 39, 116), Fix("BBB", 39.3, 116), Fix("CCC", 39.6, 116), Fix("AAA", 10, 20));
        Put("apts.txt", "ZZZZ  TEST FIELD                 100 40.000000    116.000000    18_10000_40.013715_116.000000_187_110.10 36_10000_39.986285_116.000000_007_--- ");
        Put("awys.txt", "W1      0001 AAA                 39.000000     116.000000    B    ", "W1      0002 BBB                 39.300000     116.000000    B    ",
            "W1      0003 CCC                 39.600000     116.000000    B    ", "W1      0004 FAR                 10.000000     20.000000     B    ");
        Put("sids.txt");
        Put("stars.txt", "[ZZZZ]", "T    CCC1A        CCC1A        36 ; PBN", "T    CCC2B        CCC2B        18,36 ; PBN", "",
            Star("CCC1A", "AAA", "13800+", "---", 39, 116), Star("CCC1A", "CCC", "6900-", "36", 39.6, 116), "[YYYY]");
        var profile = Path.Combine(_root, "Files", "Profiles", "ZTST");
        Directory.CreateDirectory(Path.Combine(profile, "Maps", "ZZZZ"));
        File.WriteAllText(Path.Combine(profile, "Profile.xml"), "<Profile/>");
        File.WriteAllText(Path.Combine(profile, "Airspace.xml"), "<Airspace><SystemRunways><Airport Name=\"ZZZZ\"/></SystemRunways></Airspace>");
        File.WriteAllText(Path.Combine(profile, "Maps", "Base.xml"), """
            <Maps>
              <Map Type="System2" CustomColourName="AirwayLine"><Line><Point>AAA.W1.CCC</Point></Line></Map>
              <Map Type="System2" CustomColourName="SectorBoundary"><Line>+400000.000+1160000.000/+403000.000+1163000.000</Line><Line>AAA/NOPE/BBB</Line></Map>
              <Map Type="System2" CustomColourName="DeparturePath"><Line>AAA/BBB</Line></Map>
            </Maps>
            """);
        File.WriteAllText(Path.Combine(profile, "Maps", "ZZZZ", "Ground.xml"), """
            <Maps><Map Type="Ground_TWY" Center="+40.0+116.0"><Infill>+40.0+116.0/+40.1+116.0/+40.1+116.1</Infill></Map>
            <Map Type="Ground_TWY" CustomColourName="Ground_text_taxiway"><Label><Point Name="M0">+40.05+116.05</Point></Label></Map></Maps>
            """);
        File.WriteAllText(Path.Combine(profile, "Maps", "ZZZZ", "Broken.xml"), "<Maps><Map>");
    }

    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public void NavDataResolvesNearestPointsAirwaysAndVariation()
    {
        var nav = new NavDataFolder(NavPath);
        var near = new LatLon(40, 116);
        Assert.Equal(39, nav.Find("AAA", near)!.Position.Lat);
        Assert.Null(nav.Find("FAR", near));
        Assert.Equal(["BBB"], nav.Along("W1", "AAA", "CCC", near)!.Select(p => p.Name));
        Assert.Equal(["BBB"], nav.Along("W1", "CCC", "AAA", near)!.Select(p => p.Name));
        Assert.Null(nav.Along("W1", "AAA", "FAR", near));
        Assert.Equal(-7, nav.VariationAt(near), 0.1);
        Assert.Equal(["18", "36"], nav.Runways.Select(r => r.Id));
    }

    [Fact]
    public void ProceduresKeepAltitudesAndRunways()
    {
        var stars = new NavDataFolder(NavPath).ProceduresAt("ZZZZ");
        var star = Assert.Single(stars);
        Assert.Equal(("CCC1A", "36", ProcedureKind.Star), (star.Name, star.Runway, star.Kind));
        Assert.Equal([new ProcedureAltitude(13800, '+'), new ProcedureAltitude(6900, '-')], star.Legs.Select(l => l.Altitude!.Value));
    }

    [Fact]
    public void ProfileBecomesAMap()
    {
        var folder = ControllerClientFolder.Open(_root)!;
        var profile = folder.ProfileFor("ZZZZ")!;
        Assert.Null(folder.ProfileFor("KJFK"));
        var map = ControllerProfile.Load(profile, new NavDataFolder(NavPath));
        Assert.Equal("ZTST", map.Name);
        Assert.Equal(2, map.Lines.Count(l => l.Layer == ControllerProfile.Airway));
        Assert.Equal(2, map.Lines.Count(l => l.Layer == ControllerProfile.Boundary));
        Assert.Equal(3, map.Lines.Count(l => l.Layer == ControllerProfile.Ground)); // 多边形闭合
        Assert.Equal(40.5, map.Lines.First(l => l.Layer == ControllerProfile.Boundary).To.Lat, 1e-9);
        Assert.Equal("M0", Assert.Single(map.Labels).Text);
        Assert.Equal(-7, map.MagneticVariation, 0.1);
        Assert.DoesNotContain(map.Points, p => p.Position.Lat < 30);
        Assert.Equal(2, map.Warnings.Count); // 坏文件、找不到的点
    }
}
