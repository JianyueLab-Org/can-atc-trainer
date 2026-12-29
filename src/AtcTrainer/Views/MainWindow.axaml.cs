using AtcTrainer.Core.Nav;
using System.Collections.Specialized;
using System.ComponentModel;
using AtcTrainer.Controls;
using AtcTrainer.Core.Sim;
using AtcTrainer.ViewModels;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace AtcTrainer.Views;

public partial class MainWindow : Window
{
    private LabelMenu? _labelMenu;
    private MainViewModel Vm => (MainViewModel)DataContext!;

    public MainWindow()
    {
        InitializeComponent();
        // 在按钮、列表处理按键之前拿到全局快捷键
        AddHandler(KeyDownEvent, OnShortcut, RoutingStrategies.Tunnel);
        AddHandler(TextInputEvent, OnStrayText, RoutingStrategies.Tunnel);
        OnEnter(HeadingBox, () => Vm.SetHeadingCommand.Execute("FH"));
        OnEnter(AltitudeBox, () => Vm.SetAltitudeCommand.Execute(null));
        OnEnter(SpeedBox, () => Vm.SetSpeedCommand.Execute(null));
        OnEnter(FixBox, () => Vm.DirectToCommand.Execute(null));
        OnEnter(SquawkBox, () => Vm.SetSquawkCommand.Execute(null));
        OnEnter(CommandLine, () => Vm.SubmitCommand.Execute(null));
    }

    private static void OnEnter(TextBox box, Action action) =>
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { action(); e.Handled = true; } };

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is not MainViewModel vm) return;
        Scope.Attach(vm.Sim);
        Scope.AircraftPicked += vm.Select;
        Scope.CommandDrawn += (a, text) => vm.Run(a, text);
        ManualLabels.IsChecked = Scope.ManualLabels = vm.Settings.ManualLabels;
        _labelMenu = new LabelMenu(vm, (Panel)Scope.Parent!, Scope);
        Scope.LabelFieldPicked += _labelMenu.Open;
        vm.Ticked += Scope.Advance;
        vm.SelectionChanged += Scope.Select;
        vm.WorldChanged += fit =>
        {
            Scope.ClearTrails();
            Scope.SetNav(vm.Sim.Nav, fit);
            if (fit) Scope.Fit();
        };
        vm.PropertyChanged += OnVmChanged;
        vm.Log.CollectionChanged += OnLogChanged;
        MarkRate();
    }

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        CommandLine.Focus();
        await Vm.RestoreAsync();
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.Rate)) MarkRate();
    }

    private void MarkRate()
    {
        foreach (var b in Rates.Children.OfType<Button>())
            b.Classes.Set("on", double.Parse((string)b.Tag!) == Vm.Rate);
    }

    private void OnLogChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // 用户往上翻时不抢滚动位置
        if (LogScroll.Offset.Y + LogScroll.Viewport.Height >= LogScroll.Extent.Height - 30)
            Dispatcher.UIThread.Post(LogScroll.ScrollToEnd, DispatcherPriority.Background);
    }

    // —— 键盘 ——

    private void OnShortcut(object? sender, KeyEventArgs e)
    {
        if (_labelMenu is { IsOpen: true }) return; // 菜单自己处理按键
        var inText = FocusManager?.GetFocusedElement() is TextBox;
        var commandFocused = CommandLine.IsFocused;
        switch (e.Key)
        {
            case Key.F1: OnHelp(null, e); break;
            case Key.F5: Scope.Fit(); break;
            // R：不在输入时；正在输入用 Ctrl+R
            case Key.R when e.KeyModifiers == KeyModifiers.Control || e.KeyModifiers == KeyModifiers.None && !inText: Scope.ToggleRoute(); break;
            case Key.O when e.KeyModifiers == KeyModifiers.Control: OnOpenScenario(null, e); break;
            case Key.S when e.KeyModifiers == KeyModifiers.Control: OnSave(null, e); break;
            case Key.D1 when e.KeyModifiers == KeyModifiers.Alt: HeadingBox.Focus(); break;
            case Key.D2 when e.KeyModifiers == KeyModifiers.Alt: AltitudeBox.Focus(); break;
            case Key.D3 when e.KeyModifiers == KeyModifiers.Alt: SpeedBox.Focus(); break;
            case Key.D4 when e.KeyModifiers == KeyModifiers.Alt: FixBox.Focus(); break;
            // 空格：不在输入，或命令行还空着时，开始 / 暂停
            case Key.Space when !inText || commandFocused && Vm.CommandText.Length == 0: Vm.TogglePause(); break;
            case Key.Up when commandFocused: Vm.History(-1); CommandLine.CaretIndex = Vm.CommandText.Length; break;
            case Key.Down when commandFocused: Vm.History(1); CommandLine.CaretIndex = Vm.CommandText.Length; break;
            case Key.Escape:
                if (Scope.CancelDrag()) break;
                if (commandFocused && Vm.CommandText.Length > 0) Vm.CommandText = "";
                else if (inText && !commandFocused) CommandLine.Focus();
                else { Vm.Select(null); CommandLine.Focus(); }
                break;
            default: return;
        }
        e.Handled = true;
    }

    /// <summary>焦点不在输入框时直接打字，进命令行。</summary>
    private void OnStrayText(object? sender, TextInputEventArgs e)
    {
        if (_labelMenu is { IsOpen: true } || string.IsNullOrWhiteSpace(e.Text) || FocusManager?.GetFocusedElement() is TextBox or ComboBox) return;
        CommandLine.Focus();
        Vm.CommandText += e.Text;
        CommandLine.CaretIndex = Vm.CommandText.Length;
        e.Handled = true;
    }

    // —— 工具栏 ——

    private void OnToolbarPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e);
    }

    private void OnToolbarDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Border or Grid or TextBlock)
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void OnMinimize(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void OnClose(object? sender, RoutedEventArgs e) => Close();
    private void OnFit(object? sender, RoutedEventArgs e) => Scope.Fit();

    private void OnLayer(object? sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton { Tag: string tag } && Enum.TryParse<ScopeLayers>(tag, out var layer)) Scope.ToggleLayer(layer);
    }

    private void OnManualLabels(object? sender, RoutedEventArgs e)
    {
        Vm.Settings.ManualLabels = Scope.ManualLabels = ManualLabels.IsChecked == true;
        Vm.Settings.Save();
    }

    private void OnTrafficDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (Vm.Selected is { } a) Scope.CenterOn(a.Position);
    }

    private async Task<string?> PickAsync(string title, string name, string pattern, string last)
    {
        var start = Path.GetDirectoryName(last) is { Length: > 0 } dir && Directory.Exists(dir) ? await StorageProvider.TryGetFolderFromPathAsync(dir) : null;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            SuggestedStartLocation = start,
            FileTypeFilter = [new FilePickerFileType(name) { Patterns = [pattern] }, FilePickerFileTypes.All]
        });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    private async void OnOpenScenario(object? sender, RoutedEventArgs e)
    {
        if (await PickAsync(L.T("打开剧本"), L.T("EuroScope 剧本"), "*.txt", Vm.Settings.LastScenario) is { } path) await Vm.OpenScenarioAsync(path);
    }

    private async void OnOpenSector(object? sender, RoutedEventArgs e)
    {
        if (await PickAsync(L.T("打开扇区文件"), L.T("EuroScope 扇区"), "*.sct", Vm.Settings.LastSector) is { } path) await Vm.OpenSectorAsync(path);
    }

    private async void OnOpenProfile(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = L.T("选择情报区配置包（里面有 Profile.xml）") });
        if (folders.Count == 0 || folders[0].TryGetLocalPath() is not { } path) return;
        if (ControllerProfile.Exists(path)) await Vm.OpenSectorAsync(path);
        else Vm.Write(L.T("这个目录不是配置包：没有 Profile.xml 或 Maps。"), kind: LogKind.Error);
    }

    private async void OnAutoSector(object? sender, RoutedEventArgs e)
    {
        Vm.Settings.LastSector = "";
        Vm.Settings.Save();
        await Vm.ReloadNavDataAsync();
    }

    private async void OnOpenDemo(object? sender, RoutedEventArgs e) =>
        await Vm.OpenScenarioAsync(Path.Combine(AppContext.BaseDirectory, "samples", "ZBAA_DEMO.txt"));

    private async void OnSave(object? sender, RoutedEventArgs e)
    {
        if (!Vm.HasScenario) return;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = L.T("另存当前局面"),
            SuggestedFileName = $"{Vm.ScenarioTitle}_{Vm.SimTime.Replace(":", "")}.txt",
            DefaultExtension = "txt",
            FileTypeChoices = [new FilePickerFileType(L.T("EuroScope 剧本")) { Patterns = ["*.txt"] }]
        });
        if (file?.TryGetLocalPath() is { } path) Vm.SaveScenario(path);
    }

    private async void OnToggleLink(object? sender, RoutedEventArgs e)
    {
        // 没填账号时先打开设置
        if (!Vm.IsLinked && !Vm.CanConnect)
        {
            Vm.Write(L.T("请先填写 CID 和密码。"), kind: LogKind.Error);
            if (!await ShowSettingsAsync() || !Vm.CanConnect) return;
        }
        Vm.ToggleLink();
    }

    private async void OnSettings(object? sender, RoutedEventArgs e) => await ShowSettingsAsync();

    private async Task<bool> ShowSettingsAsync()
    {
        var settings = new SettingsViewModel(Vm);
        Shade.IsVisible = true;
        try { return await new SettingsWindow { DataContext = settings }.ShowDialog<bool>(this); }
        finally { settings.Detach(); Shade.IsVisible = false; }
    }

    private HelpWindow? _help;

    private void OnHelp(object? sender, RoutedEventArgs e)
    {
        if (_help is not null) { _help.Activate(); return; }
        _help = new HelpWindow(Vm.Sim.Commands.All);
        _help.Closed += (_, _) => _help = null;
        _help.Show(this);
    }
}
