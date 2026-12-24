using AtcTrainer.Core.Commands;
using AtcTrainer.Core.Sim;
using AtcTrainer.Core.Units;

namespace AtcTrainer.Core.Plugins;

/// <summary>插件入口。目录 Plugins/&lt;任意名&gt;/ 下放 plugin.json 和程序集。</summary>
public interface IAtcPlugin : IDisposable
{
    void Initialize(IPluginHost host);
}

public interface IPluginHost
{
    /// <summary>插件自己的目录。</summary>
    string PluginDirectory { get; }
    SimEngine Sim { get; }
    void AddUnitSystem(IUnitSystem units);
    /// <summary>加一条指令；与已有指令重名时抛 ArgumentException。</summary>
    void AddCommand(Command command);
    /// <summary>在航空器面板“插件”区加一个按钮，点击时传入当前选中的航空器。</summary>
    void AddAircraftAction(string title, Action<Aircraft> action);
    /// <summary>写到消息栏。</summary>
    void Log(string message);
}

/// <summary>plugin.json：{"id":"metric-units","name":"公制单位","version":"1.0.0","apiVersion":1,"entry":"MetricUnits.dll","type":"MetricUnits.Plugin"}</summary>
public sealed record PluginManifest(string Id, string Name, string Version, int ApiVersion, string Entry, string Type, string Description = "");

public sealed record AircraftAction(string PluginName, string Title, Action<Aircraft> Run);

/// <summary>插件管理界面的一行。</summary>
public sealed record PluginInfo(PluginManifest Manifest, string Directory, bool Enabled, bool Loaded, string? Error);
