using System.Collections.ObjectModel;
using AtcTrainer.Core.Nav;
using AtcTrainer.Core.Net;
using AtcTrainer.Core.Plugins;
using AtcTrainer.Core.Settings;
using AtcTrainer.Core.Units;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AtcTrainer.ViewModels;

public sealed partial class PluginRow(PluginManager manager, PluginInfo info) : ObservableObject
{
    public string Id => info.Manifest.Id;
    public string Title => $"{L.T(info.Manifest.Name)}  {info.Manifest.Version}";
    public string Description => info.Error is { } e ? L.F($"加载失败：{e}") : L.T(info.Manifest.Description);
    public bool Failed => info.Error is not null;
    public bool Enabled
    {
        get => info.Enabled;
        set { if (value != info.Enabled) manager.SetEnabled(Id, value); }
    }
}

/// <summary>设置窗口。网络和仿真项点“确定”才写回；插件开关立即生效。</summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly AppSettings _settings;

    /// <summary>调试模式：可以自定义服务器地址。</summary>
    public bool ShowServerEndpoints { get; } = DebugOptions.Load().ShowServerEndpoints;

    [ObservableProperty] private string _cid;
    [ObservableProperty] private string _password;
    [ObservableProperty] private bool _rememberPassword;
    [ObservableProperty] private string _realName;
    [ObservableProperty] private int _ratingIndex;
    [ObservableProperty] private ServerEntry? _selectedServer;
    [ObservableProperty] private string _host;
    [ObservableProperty] private decimal? _port;
    [ObservableProperty] private int _ipPreferenceIndex;
    [ObservableProperty] private string _serverStatus = "";
    [ObservableProperty] private string _commandFrequency;
    [ObservableProperty] private bool _useReactionDelay;
    [ObservableProperty] private string _clientDirectory;
    [ObservableProperty] private IUnitSystem? _selectedUnits;
    [ObservableProperty] private string _error = "";

    public ObservableCollection<ServerEntry> Servers { get; } = [];
    public ObservableCollection<IUnitSystem> UnitSystems { get; } = [];
    public ObservableCollection<PluginRow> Plugins { get; } = [];
    public bool HasNoPlugins => Plugins.Count == 0;

    public SettingsViewModel(MainViewModel main)
    {
        _main = main;
        var s = _settings = main.Settings;
        (_cid, _password, _rememberPassword, _realName) = (s.Cid, s.Password, s.RememberPassword, s.RealName);
        _ratingIndex = Math.Clamp(s.Rating - 1, 0, 11);
        (_host, _port, _ipPreferenceIndex) = (s.FsdHost, s.FsdPort, (int)s.IpPreference);
        (_commandFrequency, _useReactionDelay) = (s.CommandFrequency, s.UseReactionDelay);
        _clientDirectory = s.ControllerClientDirectory;
        var current = new ServerEntry(L.T("当前服务器"), s.FsdHost, s.FsdPort, "");
        Servers.Add(current);
        _selectedServer = current;
        Reload();
        main.Plugins.Changed += Reload;
    }

    public void Detach() => _main.Plugins.Changed -= Reload;

    private void Reload()
    {
        Plugins.Clear();
        foreach (var p in _main.Plugins.Plugins) Plugins.Add(new PluginRow(_main.Plugins, p));
        var chosen = SelectedUnits?.Id ?? _main.Sim.Units.Id;
        UnitSystems.Clear();
        foreach (var u in _main.Plugins.UnitSystems) UnitSystems.Add(u);
        SelectedUnits = UnitSystems.FirstOrDefault(u => u.Id == chosen) ?? UnitSystems[0];
        _settings.EnabledPlugins = _main.Plugins.Plugins.Where(p => p.Enabled).Select(p => p.Manifest.Id).ToList();
        _settings.Save();
        OnPropertyChanged(nameof(HasNoPlugins));
    }

    partial void OnSelectedServerChanged(ServerEntry? value)
    {
        if (value is null) return;
        Host = value.Host;
        Port = value.Port;
    }

    [RelayCommand]
    public async Task RefreshServers()
    {
        ServerStatus = L.T("正在读取服务器列表…");
        var list = await ServerDirectory.FetchFsdAsync();
        if (list is null) { ServerStatus = L.T("读取失败，沿用当前服务器"); return; }
        var (host, port) = (Host, (int)(Port ?? 6809));
        Servers.Clear();
        foreach (var s in list) Servers.Add(s);
        var match = Servers.FirstOrDefault(s => s.Host == host && s.Port == port);
        if (match is null) Servers.Insert(0, match = new ServerEntry(ShowServerEndpoints ? L.T("自定义") : L.T("当前服务器"), host, port, ""));
        SelectedServer = match;
        ServerStatus = L.F($"{list.Count} 个服务器");
    }

    /// <summary>写回设置；有错返回 false，Error 说明原因。</summary>
    public bool Apply()
    {
        var frequency = CommandFrequency.Trim();
        if (frequency.Length > 0 && FsdText.Recipient(frequency).Length == 0) { Error = L.T("指令频率格式应为 118.000 到 136.990，如 120.600"); return false; }
        if (ShowServerEndpoints && Host.Trim().Length == 0) { Error = L.T("服务器地址不能为空"); return false; }
        var directory = ClientDirectory.Trim();
        if (directory.Length > 0 && ControllerClientFolder.Open(directory) is null) { Error = L.T("管制客户端目录里没有 Files\\NavData"); return false; }
        var s = _settings;
        var moved = s.ControllerClientDirectory != directory;
        s.ControllerClientDirectory = directory;
        (s.Cid, s.Password, s.RememberPassword, s.RealName) = (Cid.Trim(), Password, RememberPassword, RealName.Trim());
        s.Rating = RatingIndex + 1;
        (s.FsdHost, s.FsdPort) = (Host.Trim(), (int)(Port ?? 6809));
        s.IpPreference = (IpPreference)Math.Max(0, IpPreferenceIndex);
        (s.CommandFrequency, s.UseReactionDelay) = (frequency, UseReactionDelay);
        s.UnitSystemId = SelectedUnits?.Id ?? "ft-kt";
        s.Warning = null;
        s.Save();
        _main.Sim.UseReactionDelay = s.UseReactionDelay;
        _main.SelectUnits(s.UnitSystemId);
        if (moved) _ = _main.ReloadNavDataAsync();
        if (s.Warning is { } warning) _main.Write(warning, kind: LogKind.Error);
        return true;
    }
}
