using AtcTrainer.Core.Plugins;
using AtcTrainer.Core.Settings;
using AtcTrainer.Core.Sim;
using AtcTrainer.Core.Units;

namespace AtcTrainer.Tests;

/// <summary>高度和速度单位各自切换，以及自带插件默认启用。</summary>
public sealed class UnitSwitchTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("atc-units").FullName;
    private string SettingsPath => Path.Combine(_root, "s.json");

    public void Dispose() => Directory.Delete(_root, true);

    /// <summary>插件注册的单位制，按界面的方式用单位字符串找。</summary>
    private sealed class Host : IPluginHost
    {
        public List<IUnitSystem> Units { get; } = [FeetKnots.Instance];
        public Host() => new MetricUnits.Plugin().Initialize(this);
        public void AddUnitSystem(IUnitSystem units) => Units.Add(units);
        public IUnitSystem Find(string altitude, string speed) => Units.Single(u => u.AltitudeUnit == altitude && u.SpeedUnit == speed);
        public SimEngine Sim { get; } = new();
        public string PluginDirectory => "";
        public void AddCommand(AtcTrainer.Core.Commands.Command command) { }
        public void AddAircraftAction(string title, Action<Aircraft> run) { }
        public void Log(string message) { }
    }

    [Theory]
    [InlineData("FT", "KT", "ft-kt")]
    [InlineData("M", "KM/H", "m-kmh")]
    [InlineData("M", "KT", "m-kt")]
    [InlineData("FT", "KM/H", "ft-kmh")]
    public void EveryCombinationRoundTrips(string altitude, string speed, string id)
    {
        var units = new Host().Find(altitude, speed);
        Assert.Equal(id, units.Id);
        for (var feet = 0; feet <= 48000; feet += 37)
        {
            var text = units.FormatAltitude(feet);
            Assert.True(units.TryParseAltitude(text + units.AltitudeUnit, out var value), text);
            Assert.InRange(value, feet - 20, feet + 20); // 显示取整到 10
            Assert.Equal(text, units.FormatAltitude(value));
        }
        for (var knots = 30; knots <= 600; knots++)
        {
            var text = units.FormatSpeed(knots);
            Assert.True(units.TryParseSpeed(text + units.SpeedUnit, out var value), text);
            Assert.InRange(value, knots - 1, knots + 1);
            Assert.Equal(text, units.FormatSpeed(value));
        }
    }

    [Theory]
    [InlineData("M", "KM/H")]
    [InlineData("M", "KT")]
    [InlineData("FT", "KM/H")]
    public void WrittenUnitWins(string altitude, string speed)
    {
        var units = new Host().Find(altitude, speed);
        foreach (var (text, feet) in new[] { ("900FT", 900), ("27600 ft", 27600), ("FL276", 27600), ("8400M", 27600), ("900 m", 3000), ("S0840", 27600) })
        {
            Assert.True(units.TryParseAltitude(text, out var value), text);
            Assert.Equal(feet, value, 6);
        }
        foreach (var (text, knots) in new[] { ("250KT", 250), ("250 kts", 250), ("463KMH", 250), ("463 km/h", 250), ("926KM/H", 500) })
        {
            Assert.True(units.TryParseSpeed(text, out var value), text);
            Assert.Equal(knots, value, 6);
        }
        foreach (var text in new[] { "", "M", "-900M", "ABCM", "9999999999M", "9999999999FT" }) Assert.False(units.TryParseAltitude(text, out _), text);
        foreach (var text in new[] { "", "KMH", "0KM/H", "0KT", "9999999999KMH" }) Assert.False(units.TryParseSpeed(text, out _), text);
    }

    /// <summary>高度层表以上还能一档一档加减，不会跳回表顶。</summary>
    [Fact]
    public void MetricStepsContinueAboveTheTable()
    {
        var units = new Host().Find("M", "KM/H");
        units.TryParseAltitude("14900M", out var top);
        var up = units.StepAltitude(top, 2);
        Assert.Equal("16100", units.FormatAltitude(up));
        Assert.Equal("14900", units.FormatAltitude(units.StepAltitude(up, -2)));
        Assert.Equal("14300", units.FormatAltitude(units.StepAltitude(up, -3)));
    }

    [Fact]
    public void BareNumbersUseTheDisplayedUnit()
    {
        var host = new Host();
        var (metres, feet) = (host.Find("M", "KT"), host.Find("FT", "KM/H"));
        Assert.True(metres.TryParseAltitude("8400", out var a) & metres.TryParseSpeed("250", out var s));
        Assert.Equal((27600, 250), (a, s));
        Assert.True(feet.TryParseAltitude("120", out a) & feet.TryParseSpeed("463", out s));
        Assert.Equal(12000, a);
        Assert.Equal(250, s, 6);
    }

    // 起点不在整档上时先到相邻整档；按面板的走法，每步都经过“格式化 + 后缀 → 解析”
    [Theory]
    [InlineData("FT", "KT", "28000", "29000", "27000", "260", "270", "250")]
    [InlineData("M", "KM/H", "8400", "8900", "8100", "480", "500", "460")]
    [InlineData("M", "KT", "8400", "8900", "8100", "260", "270", "250")]
    [InlineData("FT", "KM/H", "28000", "29000", "27000", "480", "500", "460")]
    public void StepsStayOnTheGrid(string altitude, string speed, string up, string up2, string down, string faster, string faster2, string slower)
    {
        var units = new Host().Find(altitude, speed);
        double Alt(double from, int steps)
        {
            Assert.True(units.TryParseAltitude(units.FormatAltitude(units.StepAltitude(from, steps)) + units.AltitudeUnit, out var value));
            return value;
        }
        double Spd(double from, int steps)
        {
            Assert.True(units.TryParseSpeed(units.FormatSpeed(units.StepSpeed(from, steps)) + units.SpeedUnit, out var value));
            return value;
        }

        Assert.Equal(up, units.FormatAltitude(Alt(27100, 1)));
        Assert.Equal(up2, units.FormatAltitude(Alt(Alt(27100, 1), 1)));
        Assert.Equal(down, units.FormatAltitude(Alt(Alt(27100, 1), -1)));
        Assert.Equal(faster, units.FormatSpeed(Spd(253, 1)));
        Assert.Equal(faster2, units.FormatSpeed(Spd(Spd(253, 1), 1)));
        Assert.Equal(slower, units.FormatSpeed(Spd(Spd(253, 1), -1)));
    }

    [Theory]
    [InlineData(null, new[] { "metric-units" })]
    [InlineData("""{"cid":"990001"}""", new[] { "metric-units" })]
    [InlineData("""{"enabled_plugins":["my-plugin"]}""", new[] { "my-plugin", "metric-units" })]
    [InlineData("""{"enabled_plugins":["metric-units"]}""", new[] { "metric-units" })]
    [InlineData("""{"enabled_plugins":[],"bundled_plugins_enabled":true}""", new string[0])]
    public void BundledPluginIsEnabledOnce(string? json, string[] expected)
    {
        if (json is not null) File.WriteAllText(SettingsPath, json);
        var s = AppSettings.Load(SettingsPath);
        Assert.Equal(expected, s.EnabledPlugins);
        Assert.Equal("ft-kt", s.UnitSystemId); // 默认显示不变
    }

    [Fact]
    public void TurnedOffPluginStaysOff()
    {
        var s = AppSettings.Load(SettingsPath);
        s.EnabledPlugins = []; // 设置窗口会整个重写列表
        s.Save();
        s = AppSettings.Load(SettingsPath);
        Assert.Empty(s.EnabledPlugins);
        s.Save();
        Assert.Empty(AppSettings.Load(SettingsPath).EnabledPlugins);
    }
}
