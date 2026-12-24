using System.Reflection;
using AtcTrainer.Core.Commands;
using AtcTrainer.Core.Plugins;
using AtcTrainer.Core.Sim;
using AtcTrainer.Core.Units;

namespace AtcTrainer.Tests;

/// <summary>插件样本直接写在测试程序集里，由 PluginManager 从复制出来的 dll 再加载一份。</summary>
public sealed class GoodPlugin : IAtcPlugin
{
    public void Initialize(IPluginHost host)
    {
        host.AddUnitSystem(new BrokenUnits());
        host.AddCommand(new Command(["XBOOM"], "XBOOM", "", _ => throw new InvalidOperationException("boom"), Global: true));
        host.AddAircraftAction("炸", _ => throw new InvalidOperationException("boom"));
        host.Log("hello");
    }

    public void Dispose() => throw new InvalidOperationException("dispose");
}

public sealed class HalfPlugin : IAtcPlugin
{
    public void Initialize(IPluginHost host)
    {
        host.AddCommand(new Command(["XHALF"], "XHALF", "", _ => CommandResult.Success("")));
        throw new InvalidOperationException("half");
    }

    public void Dispose() { }
}

public sealed class BrokenUnits : IUnitSystem
{
    public string Id => "broken";
    public string Name => "坏单位";
    public string AltitudeUnit => "X";
    public string SpeedUnit => "Y";
    public string FormatAltitude(double feet) => throw new InvalidOperationException();
    public string FormatSpeed(double knots) => "1";
    public string FormatAltitudeTag(double feet) => "1";
    public string FormatSpeedTag(double knots) => "1";
    public bool TryParseAltitude(string text, out double feet) => throw new InvalidOperationException();
    public bool TryParseSpeed(string text, out double knots) { knots = 1; return true; }
    public double StepAltitude(double feet, int steps) => throw new InvalidOperationException();
    public double StepSpeed(double knots, int steps) => knots;
}

public sealed class PluginTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "atc-plugins-" + Guid.NewGuid().ToString("N"));
    private readonly SimEngine _sim = new();
    private readonly PluginManager _manager;
    private readonly List<string> _messages = [];

    public PluginTests()
    {
        _manager = new PluginManager(_sim);
        _manager.Message += _messages.Add;
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        _manager.Dispose();
        // 可回收上下文释放 dll 需要几轮 GC；删不掉就留给系统清理临时目录
        for (var i = 0; i < 5 && Directory.Exists(_root); i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            try { Directory.Delete(_root, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private void Add(string id, string type, string? entry = null, int api = 1, string? folder = null)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, folder ?? id)).FullName;
        var dll = Assembly.GetExecutingAssembly().Location;
        File.Copy(dll, Path.Combine(dir, Path.GetFileName(dll)));
        File.WriteAllText(Path.Combine(dir, "plugin.json"), System.Text.Json.JsonSerializer.Serialize(
            new { id, name = id, version = "1", apiVersion = api, entry = entry ?? Path.GetFileName(dll), type }));
    }

    private PluginInfo Info(string id) => _manager.Plugins.Single(p => p.Manifest.Id == id);

    [Fact]
    public void NothingLoadsUnlessEnabledAndDisableRemovesEverything()
    {
        Add("good", typeof(GoodPlugin).FullName!);
        _manager.Scan(_root, new HashSet<string>());
        Assert.False(Info("good").Loaded);
        Assert.Single(_manager.UnitSystems);
        Assert.Null(_sim.Commands.Find("XBOOM"));

        var changed = 0;
        _manager.Changed += () => changed++;
        _manager.SetEnabled("good", true);
        Assert.True(Info("good") is { Loaded: true, Enabled: true, Error: null });
        Assert.Equal(1, changed);
        Assert.Contains(_messages, m => m.Contains("hello"));

        var units = _manager.UnitSystems[1];
        _sim.Units = units;
        Assert.Equal("---", units.FormatAltitude(1));
        Assert.False(units.TryParseAltitude("1", out _));
        Assert.Equal(500, units.StepAltitude(500, 1));
        Assert.Contains("boom", _sim.Commands.Find("XBOOM")!.Execute(new CommandContext(_sim, null, [], "")).Message);
        _manager.AircraftActions.Single().Run(new Aircraft { Callsign = "A" });
        Assert.Contains(_messages, m => m.Contains("“炸”出错"));

        _manager.SetEnabled("good", false); // Dispose 会抛，不能影响撤销
        Assert.Same(FeetKnots.Instance, _sim.Units);
        Assert.Single(_manager.UnitSystems);
        Assert.Empty(_manager.AircraftActions);
        Assert.Null(_sim.Commands.Find("XBOOM"));

        _manager.SetEnabled("good", true); // 可以再次启用
        Assert.True(Info("good").Loaded);
    }

    [Fact]
    public void BadPluginsAreIsolated()
    {
        Add("api", typeof(GoodPlugin).FullName!, api: 2);
        Add("escape", typeof(GoodPlugin).FullName!, entry: "../good/AtcTrainer.Tests.dll");
        Add("half", typeof(HalfPlugin).FullName!);
        Add("good", typeof(GoodPlugin).FullName!);
        Add("missing", "No.Such.Type");
        Add("wrong", typeof(BrokenUnits).FullName!);
        Add("good", typeof(GoodPlugin).FullName!, folder: "z-duplicate");
        Directory.CreateDirectory(Path.Combine(_root, "junk"));
        File.WriteAllText(Path.Combine(_root, "junk", "plugin.json"), "{ not json");

        _manager.Scan(_root, new HashSet<string> { "api", "escape", "half", "good", "missing", "wrong", "junk" });

        Assert.Equal(8, _manager.Plugins.Count);
        Assert.Single(_manager.Plugins, p => p.Loaded);
        Assert.Equal(7, _manager.Plugins.Count(p => p.Error is not null));
        Assert.Null(_sim.Commands.Find("XHALF")); // 初始化中途失败，已登记的指令要撤回
        Assert.NotNull(_sim.Commands.Find("XBOOM"));
    }

    [Fact]
    public void MissingDirectoryIsFine()
    {
        _manager.Scan(Path.Combine(_root, "none"), new HashSet<string>());
        _manager.SetEnabled("none", true);
        Assert.Empty(_manager.Plugins);
    }

    [Fact]
    public void RealMetricPluginLoads()
    {
        var dll = typeof(MetricUnits.Plugin).Assembly.Location;
        var dir = Directory.CreateDirectory(Path.Combine(_root, "MetricUnits")).FullName;
        File.Copy(dll, Path.Combine(dir, "MetricUnits.dll"));
        File.Copy(Path.Combine(AppContext.BaseDirectory, "metric-plugin.json"), Path.Combine(dir, "plugin.json"));
        _manager.Scan(_root, new HashSet<string> { "metric-units" });
        Assert.True(Info("metric-units").Loaded, Info("metric-units").Error);
        Assert.Equal("8400", _manager.UnitSystems[1].FormatAltitude(27600));
    }
}
