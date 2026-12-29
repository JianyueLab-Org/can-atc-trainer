using System.Collections.ObjectModel;
using System.Diagnostics;
using AtcTrainer.Core;
using AtcTrainer.Core.Commands;
using AtcTrainer.Core.Nav;
using AtcTrainer.Core.Net;
using AtcTrainer.Core.Plugins;
using AtcTrainer.Core.Scenarios;
using AtcTrainer.Core.Settings;
using AtcTrainer.Core.Sim;
using AtcTrainer.Core.Units;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AtcTrainer.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private TimeSpan _lastTick, _lastRefresh;
    private readonly List<string> _history = [];
    private int _historyIndex;

    public AppSettings Settings { get; }
    public SimEngine Sim { get; } = new();
    public PluginManager Plugins { get; }
    public FsdLink Link { get; } = new();

    public ObservableCollection<AircraftRow> Rows { get; } = [];
    public ObservableCollection<LogEntry> Log { get; } = [];
    public ObservableCollection<string> RouteFixes { get; } = [];
    public ObservableCollection<string> RunwayChoices { get; } = [];
    public ObservableCollection<AircraftAction> PluginActions { get; } = [];

    /// <summary>仿真推进后（雷达图重画）。</summary>
    public event Action? Ticked;
    /// <summary>导航数据或剧本换了（参数：是否重新取景）。</summary>
    public event Action<bool>? WorldChanged;
    public event Action<Aircraft?>? SelectionChanged;

    [ObservableProperty] private AircraftRow? _selectedRow;
    [ObservableProperty] private bool _hasSelection;
    [ObservableProperty] private bool _hasScenario;
    [ObservableProperty] private string _scenarioTitle = L.T("未打开剧本");
    [ObservableProperty] private string _sectorTitle = L.T("未加载扇区");
    [ObservableProperty] private string _simTime = "00:00:00";
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private double _rate = 1;
    [ObservableProperty] private string _countText = "";
    [ObservableProperty] private bool _isLinked;
    /// <summary>雷达图上的醒目提示：没有扇区或航路点缺失。空表示没有问题。</summary>
    [ObservableProperty] private string _routeWarning = "";
    [ObservableProperty] private string _rateText = "";
    [ObservableProperty] private string _linkText = L.T("离线");

    // —— 选中航空器 ——
    [ObservableProperty] private string _detailTitle = "";
    [ObservableProperty] private string _detailRoute = "";
    [ObservableProperty] private string _detailStatus = "";
    [ObservableProperty] private string _currentHeading = "";
    [ObservableProperty] private string _targetHeading = "";
    [ObservableProperty] private string _currentAltitude = "";
    [ObservableProperty] private string _targetAltitude = "";
    [ObservableProperty] private string _currentSpeed = "";
    [ObservableProperty] private string _targetSpeed = "";
    [ObservableProperty] private string _verticalSpeed = "";
    [ObservableProperty] private string _squawk = "";
    [ObservableProperty] private bool _isPendingSelected;
    [ObservableProperty] private bool _isGroundSelected;
    [ObservableProperty] private bool _isAirborneSelected;
    [ObservableProperty] private bool _isExpedite;
    [ObservableProperty] private bool _isAutoDescent;
    [ObservableProperty] private bool _isAutoSpeed;
    [ObservableProperty] private bool _isAutoApproach;
    [ObservableProperty] private string _headingInput = "";
    [ObservableProperty] private string _altitudeInput = "";
    [ObservableProperty] private string _speedInput = "";
    [ObservableProperty] private string _fixInput = "";
    [ObservableProperty] private string _squawkInput = "";
    [ObservableProperty] private string? _selectedRunway;

    // —— 命令行 ——
    [ObservableProperty] private string _commandText = "";
    [ObservableProperty] private string _commandHint = "";

    /// <summary>可选的单位制，由插件增减；工具栏列表用。</summary>
    public ObservableCollection<IUnitSystem> UnitSystems { get; } = [];

    public IUnitSystem? CurrentUnits
    {
        get => Sim.Units;
        set { if (value is not null && value != Sim.Units) ChooseUnits(value); } // 列表重建时会短暂写回 null
    }

    public bool CanSwitchUnits => UnitSystems.Count > 1;
    public string AltitudeUnit => Sim.Units.AltitudeUnit;
    public string SpeedUnit => Sim.Units.SpeedUnit;
    public Aircraft? Selected => SelectedRow?.Aircraft;

    public MainViewModel(AppSettings settings)
    {
        Settings = settings;
        Plugins = new PluginManager(Sim);
        Plugins.Message += m => Ui(() => Write(m));
        Plugins.Changed += () => Ui(ApplyPlugins);
        Sim.Spawned += a => { Write(L.T("入场"), a.Callsign); SyncRows(); };
        Sim.Removed += a => { Write(L.T("离场"), a.Callsign); SyncRows(); };
        Sim.PilotMessage += OnPilotMessage;
        Link.Notice += m => Ui(() => Write(m));
        Link.StatusChanged += s => Ui(() => OnLinkStatus(s));
        Link.TextReceived += t => Ui(() => OnText(t));
        Sim.UseReactionDelay = settings.UseReactionDelay;
        if (settings.Warning is { } warning) Write(warning, kind: LogKind.Error);

        Plugins.Scan(Path.Combine(AppContext.BaseDirectory, "Plugins"), settings.EnabledPlugins.ToHashSet());
        ApplyPlugins();
        SelectUnits(settings.UnitSystemId);
        UpdateHint();

        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Background, (_, _) => Tick());
        _timer.Start();
    }

    private static void Ui(Action action) => Dispatcher.UIThread.Post(action);

    // —— 主循环 ——

    private void Tick()
    {
        var now = _clock.Elapsed;
        // 窗口卡住或系统休眠后不追赶一大段时间
        var elapsed = TimeSpan.FromSeconds(Math.Min((now - _lastTick).TotalSeconds, 0.5));
        _lastTick = now;
        try { Sim.Tick(elapsed); }
        catch (Exception e)
        {
            Sim.Paused = true;
            Write(L.F($"仿真出错，已暂停：{e.Message}"), kind: LogKind.Error);
        }
        if (Link.Active) Link.Sync(Sim.Aircraft);
        if (!Sim.Paused) Ticked?.Invoke();
        if (now - _lastRefresh < TimeSpan.FromMilliseconds(250)) return;
        _lastRefresh = now;
        Refresh();
    }

    public void Refresh()
    {
        foreach (var row in Rows) row.Refresh(Sim, Link.StateOf(row.Callsign));
        SimTime = $"{(int)Sim.Time.TotalHours:00}:{Sim.Time.Minutes:00}:{Sim.Time.Seconds:00}";
        IsRunning = !Sim.Paused;
        Rate = Sim.Rate;
        RateText = Sim.Rate == 1 ? "" : $"{Sim.Rate:0.##}×";
        var pending = Rows.Count(r => r.IsPending);
        CountText = L.F($"在场 {Rows.Count - pending} · 待入场 {pending}");
        IsLinked = Link.Active;
        LinkText = Link.Active ? L.F($"在线 {Link.OnlineCount}/{Rows.Count - pending}") : L.T("离线");
        RefreshDetail();
    }

    private void SyncRows()
    {
        foreach (var gone in Rows.Where(r => !Sim.Aircraft.Contains(r.Aircraft)).ToList()) Rows.Remove(gone);
        var known = Rows.Select(r => r.Aircraft).ToHashSet();
        foreach (var a in Sim.Aircraft.Where(a => !known.Contains(a))) Rows.Add(new AircraftRow(a));
        // 在场的在前按呼号，待入场的在后按时间；只移动位置，保住选中项
        var order = Rows.OrderBy(r => r.Aircraft.Phase == FlightPhase.Pending)
            .ThenBy(r => r.Aircraft.Phase == FlightPhase.Pending ? r.Aircraft.SpawnAt : TimeSpan.Zero)
            .ThenBy(r => r.Callsign, StringComparer.Ordinal).ToList();
        for (var i = 0; i < order.Count; i++)
        {
            var at = Rows.IndexOf(order[i]);
            if (at != i) Rows.Move(at, i);
        }
        foreach (var row in Rows) row.Refresh(Sim, Link.StateOf(row.Callsign));
        UpdateRouteWarning();
    }

    private string _dismissedWarning = "";

    [RelayCommand]
    private void DismissRouteWarning() { _dismissedWarning = _fullWarning; RouteWarning = ""; }

    private string _fullWarning = "";

    private void UpdateRouteWarning()
    {
        var missing = Sim.Aircraft.SelectMany(a => Sim.MissingFixes(a)).Distinct().ToList();
        // 只按缺哪些点判断是不是新情况；飞机陆续离场不重新提示
        if (_dismissedWarning.Length > 0 && missing.All(_dismissedWarning.Split(' ').Contains)) { RouteWarning = ""; return; }
        _fullWarning = string.Join(' ', missing);
        RouteWarning = missing.Count == 0 ? ""
            : Sim.Nav.IsEmpty ? L.T("没有导航数据，飞机不能沿航路飞。请在“设置 → 仿真”指定管制客户端目录，或打开 .sct 扇区")
            : L.F($"{missing.Count} 个航路点找不到，飞机会跳过、直飞下一点：{string.Join(' ', missing.Take(8))}{(missing.Count > 8 ? " …" : "")}");
    }

    // —— 选中 ——

    public void Select(Aircraft? aircraft) => SelectedRow = aircraft is null ? null : Rows.FirstOrDefault(r => r.Aircraft == aircraft);

    partial void OnSelectedRowChanged(AircraftRow? value)
    {
        HasSelection = value is not null;
        HeadingInput = AltitudeInput = SpeedInput = FixInput = SquawkInput = "";
        RouteFixes.Clear();
        RunwayChoices.Clear();
        if (value is not null)
        {
            var a = value.Aircraft;
            var destination = a.Plan.Destination;
            var runways = Sim.Scenario.Runways.Select(r => r.Id)
                .Concat(Sim.Nav.Runways.Where(r => r.Airport == destination).Select(r => r.Id)).Distinct().Order();
            foreach (var id in runways) RunwayChoices.Add(id);
            SelectedRunway = a.AssignedRunway?.Id is { } id2 && RunwayChoices.Contains(id2) ? id2 : RunwayChoices.FirstOrDefault();
        }
        RefreshDetail();
        UpdateHint();
        SelectionChanged?.Invoke(Selected);
    }

    private void RefreshDetail()
    {
        if (Selected is not { } a) return;
        var u = Sim.Units;
        DetailTitle = a.Callsign;
        DetailRoute = string.Join("  ", new[] { a.Type, $"{a.Plan.Departure} → {a.Plan.Destination}" }.Where(s => s.Trim(' ', '→').Length > 0));
        DetailStatus = a.Status + (a.PendingCommands > 0 ? L.F($"（{a.PendingCommands} 条指令待执行）") : "");
        CurrentHeading = AircraftRow.Three(Sim.ToMagnetic(a.HeadingTrue));
        TargetHeading = a.AssignedHeadingMag is { } h ? AircraftRow.Three(h) : a.Lateral switch
        {
            LateralMode.Route => L.T("航路"), LateralMode.Approach => L.T("进近"), LateralMode.Hold => L.T("等待"), LateralMode.Orbit => L.T("盘旋"), LateralMode.Pattern => L.T("航线"), _ => "—"
        };
        CurrentAltitude = u.FormatAltitude(a.AltitudeFt);
        TargetAltitude = u.FormatAltitude(a.AssignedAltitudeFt);
        CurrentSpeed = u.FormatSpeed(a.IasKt);
        TargetSpeed = a.AssignedMach is { } m ? $"M{m:0.00}" : a.AssignedIasKt is { } s ? u.FormatSpeed(s) : L.T("自动");
        VerticalSpeed = Math.Abs(a.VerticalSpeedFpm) < 50 ? L.T("平飞") : $"{(a.VerticalSpeedFpm > 0 ? "+" : "−")}{Math.Abs(Math.Round(a.VerticalSpeedFpm / 100) * 100):0} FPM";
        Squawk = a.Squawk + a.Transponder switch { TransponderMode.Standby => L.T(" 待机"), TransponderMode.Ident => L.T(" 识别"), _ => " C" };
        IsPendingSelected = a.Phase == FlightPhase.Pending;
        IsGroundSelected = a.OnGround;
        IsAirborneSelected = a.Phase is FlightPhase.Airborne or FlightPhase.Approach;
        IsExpedite = a.Expedite;
        IsAutoDescent = a.AutoDescendFt is not null;
        IsAutoSpeed = a.AutoSpeed;
        IsAutoApproach = a.Lateral == LateralMode.Approach || Sim.WillApproach(a);
        var fixes = a.Route.Skip(a.RouteIndex).Select(l => l.Name).ToList();
        if (!fixes.SequenceEqual(RouteFixes))
        {
            RouteFixes.Clear();
            foreach (var f in fixes) RouteFixes.Add(f);
        }
    }

    // —— 下达指令 ——

    public CommandResult Run(Aircraft? target, string text, string source = "")
    {
        CommandResult result;
        try { result = Sim.Execute(target, text); }
        catch (Exception e) { result = CommandResult.Fail(L.F($"指令出错：{e.Message}")); }
        var who = target?.Callsign ?? "";
        Write($"{(source.Length > 0 ? $"[{source}] " : "")}{text}{(result.Message.Length > 0 ? "  " + result.Message : "")}", who, result.Ok ? LogKind.Command : LogKind.Error);
        SyncRows();
        Refresh();
        Ticked?.Invoke();
        return result;
    }

    /// <summary>面板按钮：参数就是指令文字。</summary>
    [RelayCommand]
    private void Order(string text) { if (Selected is { } a) Run(a, text); }

    /// <summary>自动项的开关按钮：开着就关，关着就开。</summary>
    [RelayCommand]
    private void ToggleAuto(string verb)
    {
        if (Selected is not { } a) return;
        var on = verb switch { "AD" => IsAutoDescent, "AS" => IsAutoSpeed, "AAP" => IsAutoApproach, _ => IsAutoDescent && IsAutoSpeed };
        if (verb == "AAP") Run(a, on ? "XAPP" : SelectedRunway is { } r ? $"AAP {r}" : "AAP");
        else Run(a, on ? $"{verb} OFF" : verb);
    }

    [RelayCommand]
    private void AutoAll() => Run(null, Sim.Aircraft.Any(a => a.AutoDescendFt is not null) ? "AUTOALL OFF" : "AUTOALL");

    private double BaseHeading(Aircraft a) => a.Lateral == LateralMode.Heading && a.AssignedHeadingMag is { } h ? h : Sim.ToMagnetic(a.HeadingTrue);

    [RelayCommand]
    private void NudgeHeading(string delta)
    {
        if (Selected is not { } a) return;
        var d = int.Parse(delta);
        var h = AircraftRow.Three(Geo.Normalize360(Math.Round(BaseHeading(a) / 5) * 5 + d));
        Run(a, $"{(d < 0 ? "TL" : "TR")} {h}");
    }

    [RelayCommand]
    private void SetHeading(string verb)
    {
        if (Selected is not { } a || HeadingInput.Trim().Length == 0) return;
        if (Run(a, $"{verb} {HeadingInput.Trim()}").Ok) HeadingInput = "";
    }

    internal string AltitudeText(double feet) => Sim.Units.FormatAltitude(feet) + Sim.Units.AltitudeUnit;

    [RelayCommand]
    private void NudgeAltitude(string steps)
    {
        if (Selected is { } a) Run(a, $"A {AltitudeText(Sim.Units.StepAltitude(a.AssignedAltitudeFt, int.Parse(steps)))}");
    }

    [RelayCommand]
    private void SetAltitude()
    {
        if (Selected is { } a && AltitudeInput.Trim().Length > 0 && Run(a, $"A {AltitudeInput.Trim()}").Ok) AltitudeInput = "";
    }

    [RelayCommand]
    private void NudgeSpeed(string steps)
    {
        if (Selected is not { } a) return;
        var knots = Sim.Units.StepSpeed(a.AssignedIasKt ?? a.IasKt, int.Parse(steps));
        Run(a, $"S {Sim.Units.FormatSpeed(knots)}{Sim.Units.SpeedUnit}");
    }

    [RelayCommand]
    private void SetSpeed()
    {
        if (Selected is { } a && SpeedInput.Trim().Length > 0 && Run(a, $"S {SpeedInput.Trim()}").Ok) SpeedInput = "";
    }

    [RelayCommand]
    private void DirectTo(string? fix)
    {
        fix = string.IsNullOrWhiteSpace(fix) ? FixInput.Trim() : fix;
        if (Selected is { } a && fix.Length > 0 && Run(a, $"DCT {fix}").Ok) FixInput = "";
    }

    [RelayCommand]
    private void Hold(string turn)
    {
        var fix = FixInput.Trim().Length > 0 ? FixInput.Trim() : RouteFixes.FirstOrDefault();
        if (Selected is not { } a) return;
        if (fix is null) Write(L.T("没有可等待的点，请先输入航路点。"), a.Callsign, LogKind.Error);
        else if (Run(a, $"HOLD {fix} {turn}").Ok) FixInput = "";
    }

    [RelayCommand]
    private void Approach() { if (Selected is { } a && SelectedRunway is { } r) Run(a, $"ILS {r}"); }

    /// <summary>需要跑道号的指令，用“进近”里选的跑道。</summary>
    [RelayCommand]
    private void RunwayOrder(string verb)
    {
        if (Selected is not { } a) return;
        if (SelectedRunway is { } r) Run(a, $"{verb} {r}");
        else Write(L.T("没有可选的跑道，请用命令行写明跑道号。"), a.Callsign, LogKind.Error);
    }

    [RelayCommand]
    private void SetSquawk() { if (Selected is { } a && Run(a, $"SQ {SquawkInput.Trim()}").Ok) SquawkInput = ""; }

    [RelayCommand]
    private void RunPluginAction(AircraftAction action)
    {
        if (Selected is not { } a) return;
        try { action.Run(a); }
        catch (Exception e) { Write(L.F($"插件 {action.PluginName} 出错：{e.Message}"), a.Callsign, LogKind.Error); }
        Refresh();
    }

    // —— 命令行：可在开头写（部分）呼号换目标，如 “3396 FH 090” ——

    partial void OnCommandTextChanged(string value) => UpdateHint();

    private (Aircraft? Target, string Text) Resolve(string text)
    {
        text = text.Trim();
        var parts = text.Split([' ', ','], 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 0 && Sim.Commands.Find(parts[0]) is null && Sim.Find(parts[0]) is { } named)
            return (named, parts.Length > 1 ? parts[1].Trim() : "");
        return (Selected, text);
    }

    private void UpdateHint()
    {
        var (target, text) = Resolve(CommandText);
        var verb = text.Split([',', ';']).Last().TrimStart().Split(' ')[0].ToUpperInvariant();
        var prefix = target is null ? L.T("未选中航空器") : target.Callsign;
        if (verb.Length == 0)
        {
            CommandHint = L.F($"{prefix} · 输入指令，或先写呼号：3396 FH 090　F1 查看全部指令");
            return;
        }
        if (Sim.Commands.Find(verb) is { } exact) { CommandHint = $"{prefix} · {L.T(exact.Usage)}　{L.T(exact.Description)}"; return; }
        var matches = Sim.Commands.All.Where(c => c.Names.Any(n => n.StartsWith(verb))).Take(8).Select(c => c.Names[0]).ToList();
        CommandHint = matches.Count > 0 ? $"{prefix} · {string.Join("  ", matches)}" : L.F($"{prefix} · 没有以 {verb} 开头的指令");
    }

    [RelayCommand]
    private void Submit()
    {
        var typed = CommandText.Trim();
        if (typed.Length == 0) return;
        var (target, text) = Resolve(typed);
        if (target is not null && target != Selected) Select(target);
        _history.Remove(typed);
        _history.Add(typed);
        _historyIndex = _history.Count;
        if (text.Length == 0 || Run(target, text).Ok) CommandText = "";
    }

    public void History(int step)
    {
        if (_history.Count == 0) return;
        _historyIndex = Math.Clamp(_historyIndex + step, 0, _history.Count);
        CommandText = _historyIndex < _history.Count ? _history[_historyIndex] : "";
    }

    // —— 运行控制 ——

    [RelayCommand]
    public void TogglePause()
    {
        if (!HasScenario && Sim.Aircraft.Count == 0) return;
        Sim.Paused = !Sim.Paused;
        Refresh();
    }

    [RelayCommand]
    private void SetRate(string rate) { Sim.Rate = double.Parse(rate); Refresh(); }

    // —— 文件 ——

    /// <summary>加载要一两秒，期间又打开别的时作废先前那次。</summary>
    private int _opening;

    public Task OpenSectorAsync(string path) => LoadSectorAsync(path, ++_opening);

    private async Task LoadSectorAsync(string path, int ticket)
    {
        try
        {
            var extra = await NavDataAsync();
            var profile = Directory.Exists(path);
            if (profile && extra is null) { Write(L.T("配置包需要管制客户端的 NavData，请在“设置 → 仿真”指定管制客户端目录。"), kind: LogKind.Error); return; }
            var nav = await Task.Run(() => profile ? ControllerProfile.Load(path, extra!, ScenarioCenter(Sim.Scenario)) : NavDatabase.Load(path));
            if (ticket != _opening) return;
            nav.Extra = extra;
            Sim.SetNav(nav);
            SectorTitle = nav.Name;
            Settings.LastSector = path;
            Settings.Save();
            Write(L.F($"已加载扇区 {SectorTitle}：{nav.Points.Count} 个点，{nav.Runways.Count} 个跑道方向，{nav.Procedures.Count} 个程序"));
            Warn(nav.Warnings);
            WorldChanged?.Invoke(Sim.Aircraft.Count == 0);
            UpdateRouteWarning();
            Refresh();
        }
        catch (Exception e) { Write(L.F($"打不开扇区文件：{e.Message}"), kind: LogKind.Error); }
    }

    public async Task OpenScenarioAsync(string path)
    {
        var ticket = ++_opening;
        try
        {
            var scenario = await Task.Run(() => EuroScopeScenario.Load(path));
            Warn(scenario.Warnings);
            if (scenario.Aircraft.Count == 0) { Write(L.F($"{Path.GetFileName(path)} 里没有航空器，没有载入。"), kind: LogKind.Error); return; }
            await PrepareNavAsync(scenario, ticket);
            if (ticket != _opening) return;
            Select(null);
            var warnings = Sim.Load(scenario);
            Link.AirportElevationFt = scenario.AirportElevationFt;
            HasScenario = true;
            ScenarioTitle = Path.GetFileNameWithoutExtension(path);
            Settings.LastScenario = path;
            Settings.RecentScenarios.Remove(path);
            Settings.RecentScenarios.Insert(0, path);
            if (Settings.RecentScenarios.Count > 8) Settings.RecentScenarios.RemoveRange(8, Settings.RecentScenarios.Count - 8);
            Settings.Save();
            Write(L.F($"已打开剧本 {ScenarioTitle}：{scenario.Aircraft.Count} 架，按空格开始"));
            Warn(warnings);
            SyncRows();
            WorldChanged?.Invoke(true);
            Refresh();
        }
        catch (Exception e) { Write(L.F($"打不开剧本：{e.Message}"), kind: LogKind.Error); }
    }

    public void SaveScenario(string path)
    {
        try { EuroScopeScenario.Save(Sim.Snapshot(), path); Write(L.F($"当前局面已存为 {Path.GetFileName(path)}")); }
        catch (Exception e) { Write(L.F($"保存失败：{e.Message}"), kind: LogKind.Error); }
    }

    public async Task RestoreAsync()
    {
        if (File.Exists(Settings.LastSector) || Directory.Exists(Settings.LastSector)) await OpenSectorAsync(Settings.LastSector);
        else await NavDataAsync();
    }

    // —— 管制客户端的导航数据和配置包 ——

    private ControllerClientFolder? _client;
    private Task<NavDataFolder?>? _navData;

    /// <summary>只读一次；没有管制客户端时为 null。</summary>
    private Task<NavDataFolder?> NavDataAsync() => _navData ??= LoadNavDataAsync();

    private async Task<NavDataFolder?> LoadNavDataAsync()
    {
        _client = ControllerClientFolder.Locate(Settings.ControllerClientDirectory, AppContext.BaseDirectory);
        if (_client is null) { Write(L.T("没有找到管制客户端的导航数据；可在“设置 → 仿真”指定目录，或打开 .sct 扇区。")); return null; }
        try
        {
            var data = await Task.Run(() => new NavDataFolder(_client.NavData));
            Write(L.F($"已读取管制客户端导航数据 AIRAC {data.Cycle}"));
            return data;
        }
        catch (Exception e) { Write(L.F($"读不了管制客户端导航数据：{e.Message}"), kind: LogKind.Error); return null; }
    }

    /// <summary>换了管制客户端目录后重新读取。</summary>
    public async Task ReloadNavDataAsync()
    {
        _navData = null;
        try
        {
            if (HasScenario && Settings.LastSector.Length == 0) await PrepareNavAsync(Sim.Scenario, ++_opening);
            else if (Settings.LastSector.Length > 0) await OpenSectorAsync(Settings.LastSector);
            else await NavDataAsync();
        }
        catch (Exception e) { Write(L.F($"导航数据加载失败：{e.Message}"), kind: LogKind.Error); }
    }

    private static LatLon? ScenarioCenter(Scenario scenario) =>
        scenario.Runways.Count > 0 ? scenario.Runways[0].Threshold : scenario.Aircraft.Count > 0 ? scenario.Aircraft[0].Position : null;

    /// <summary>用户没有指定扇区时，按剧本的机场自动选管制客户端配置包。</summary>
    private async Task PrepareNavAsync(Scenario scenario, int ticket)
    {
        if (Settings.LastSector.Length > 0 && !Sim.Nav.IsEmpty) return;
        // 启动时用户指定的扇区还没读完就开了剧本：先把它读完
        if (File.Exists(Settings.LastSector) || Directory.Exists(Settings.LastSector))
        {
            await LoadSectorAsync(Settings.LastSector, ticket);
            if (!Sim.Nav.IsEmpty || ticket != _opening) return;
        }
        if (await NavDataAsync() is not { } data || _client is not { } client || ScenarioCenter(scenario) is not { } center) return;
        var airport = scenario.Runways.Select(r => r.Airport).Concat(scenario.Aircraft.SelectMany(a => new[] { a.Plan?.Destination ?? "", a.Plan?.Departure ?? "" })
            .Where(a => data.Find(a, center) is { } p && Geo.DistanceNm(p.Position, center) < 60)).FirstOrDefault(a => a.Length > 0) ?? "";
        var nav = await Task.Run(() => client.ProfileFor(airport) is { } profile ? ControllerProfile.Load(profile, data, center) : ControllerProfile.Around(data, center, "NavData"));
        if (ticket != _opening) return;
        Sim.SetNav(nav);
        SectorTitle = nav.Name;
        Warn(nav.Warnings);
        WorldChanged?.Invoke(false);
        UpdateRouteWarning();
    }

    // —— 语言 ——

    /// <summary>中文 / 英文。已经写进消息栏的不改。</summary>
    [RelayCommand]
    private void SwitchLanguage()
    {
        L.English = !L.English;
        Settings.Language = L.English ? "en" : "zh";
        Settings.Save();
        if (!HasScenario) ScenarioTitle = L.T("未打开剧本");
        if (Sim.Nav.IsEmpty) SectorTitle = L.T("未加载扇区");
        Sim.RefreshStatus();
        // 单位制的名称没有变更通知，重建列表
        UnitSystems.Clear();
        foreach (var u in Plugins.UnitSystems) UnitSystems.Add(u);
        OnPropertyChanged(nameof(CurrentUnits));
        UpdateHint();
        UpdateRouteWarning();
        Refresh();
    }

    // —— 插件和单位 ——

    private void ApplyPlugins()
    {
        PluginActions.Clear();
        foreach (var action in Plugins.AircraftActions) PluginActions.Add(action);
        // 逐个增减，不清空：清空会让下拉框丢掉选中项
        foreach (var gone in UnitSystems.Except(Plugins.UnitSystems).ToList()) UnitSystems.Remove(gone);
        foreach (var added in Plugins.UnitSystems.Except(UnitSystems).ToList()) UnitSystems.Add(added);
        OnPropertyChanged(nameof(CanSwitchUnits));
        if (!Plugins.UnitSystems.Contains(Sim.Units)) Sim.Units = Plugins.UnitSystems[0];
        NotifyUnits();
    }

    public void SelectUnits(string id)
    {
        Sim.Units = Plugins.UnitSystems.FirstOrDefault(u => u.Id == id) ?? Plugins.UnitSystems[0];
        NotifyUnits();
    }

    private void NotifyUnits()
    {
        AltitudeInput = SpeedInput = ""; // 没发出去的数字是按旧单位写的
        OnPropertyChanged(nameof(CurrentUnits));
        OnPropertyChanged(nameof(AltitudeUnit));
        OnPropertyChanged(nameof(SpeedUnit));
        Refresh();
        Ticked?.Invoke();
    }

    private void ChooseUnits(IUnitSystem units)
    {
        SelectUnits(units.Id);
        Settings.UnitSystemId = units.Id;
        Settings.Save();
    }

    /// <summary>只换高度单位，速度单位不变。</summary>
    [RelayCommand]
    private void SwitchAltitudeUnit() => SwitchUnit(u => u.SpeedUnit == Sim.Units.SpeedUnit, u => u.AltitudeUnit);

    /// <summary>只换速度单位，高度单位不变。</summary>
    [RelayCommand]
    private void SwitchSpeedUnit() => SwitchUnit(u => u.AltitudeUnit == Sim.Units.AltitudeUnit, u => u.SpeedUnit);

    private void SwitchUnit(Func<IUnitSystem, bool> keepsOther, Func<IUnitSystem, string> unit)
    {
        var choices = Plugins.UnitSystems.Where(keepsOther).DistinctBy(unit).ToList();
        if (choices.Count < 2) { Write(L.T("没有别的单位可换。请在“设置 → 插件”启用“公制单位”。")); return; }
        var at = choices.FindIndex(u => unit(u) == unit(Sim.Units));
        ChooseUnits(choices[(at + 1) % choices.Count]);
    }

    // —— 联网 ——

    public bool CanConnect => Settings.Cid.Trim().Length > 0 && Settings.Password.Length > 0;

    public void ToggleLink()
    {
        try
        {
            if (Link.Active) { Link.Stop(); Write(L.T("已全部下线")); }
            else Link.Start(Settings);
        }
        catch (Exception e) { Write(L.F($"连接失败：{e.Message}"), kind: LogKind.Error); }
        Refresh();
    }

    private void OnLinkStatus(LinkStatus status)
    {
        if (status.State is LinkState.Error or LinkState.Online) Write(status.Message, status.Callsign, status.State == LinkState.Error ? LogKind.Error : LogKind.Info);
        Refresh();
    }

    private string CommandRecipient => FsdText.Recipient(Settings.CommandFrequency);

    private void OnPilotMessage(Aircraft aircraft, string text)
    {
        Write(text, aircraft.Callsign, LogKind.Pilot);
        if (Link.Active && CommandRecipient.Length > 0) Link.SendText(aircraft.Callsign, CommandRecipient, text);
    }

    private void OnText(TextMessage message)
    {
        // 没设指令频率时完全不接受文字指令：私聊也不行，否则服务器上任何席位都能操纵机组
        if (CommandRecipient.Length == 0) return;
        if (!FsdText.TryParseCommand(message, CommandRecipient, out var callsign, out var command)) return;
        if (Sim.Aircraft.FirstOrDefault(a => a.Callsign == callsign) is not { } target) return;
        var result = Run(target, command, message.Sender);
        if (!result.Ok) Link.SendText(callsign, message.Recipient.StartsWith('@') ? message.Recipient : message.Sender, result.Message);
    }

    // —— 消息栏 ——

    private void Warn(IReadOnlyList<string> warnings)
    {
        foreach (var w in warnings.Take(12)) Write(w, kind: LogKind.Error);
        if (warnings.Count > 12) Write(L.F($"另有 {warnings.Count - 12} 条警告"), kind: LogKind.Error);
    }

    public void Write(string text, string source = "", LogKind kind = LogKind.Info)
    {
        Log.Add(new LogEntry(SimTime, source, text, kind));
        if (Log.Count > 500) Log.RemoveAt(0);
    }

    public void Dispose()
    {
        _timer.Stop();
        Link.Dispose();
        Plugins.Dispose();
    }
}
