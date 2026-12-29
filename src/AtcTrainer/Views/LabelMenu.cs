using AtcTrainer.Controls;
using AtcTrainer.Core;
using AtcTrainer.Core.Sim;
using AtcTrainer.Core.Units;
using AtcTrainer.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AtcTrainer.Views;

/// <summary>
/// 点标牌上的指令高度或航向打开的菜单，用法同 can-sector 的 LevelTools：顶部按钮、输入框、列表，单击一项即下达；
/// 中键、Esc 或点别处关闭。只负责拼出指令文字，执行仍走 SimEngine.Execute。
/// </summary>
internal sealed class LabelMenu
{
    private const double ItemHeight = 24, MenuWidth = 132;
    private static readonly IBrush Fallback = Brushes.Gray;

    private readonly Popup _popup = new() { IsLightDismissEnabled = true, Placement = PlacementMode.BottomEdgeAlignedLeft };
    private readonly MainViewModel _vm;

    public LabelMenu(MainViewModel vm, Panel host, RadarScope scope)
    {
        _vm = vm;
        _popup.PlacementTarget = scope;
        host.Children.Add(_popup);
    }

    public bool IsOpen => _popup.IsOpen;
    public void Close() => _popup.IsOpen = false;

    public void Open(Aircraft aircraft, LabelField field, Rect at)
    {
        Close();
        var heading = field == LabelField.Heading;
        var verb = "FH";
        var input = new TextBox { Classes = { "mono" }, PlaceholderText = heading ? L.T("输入航向") : L.T("输入高度"), HorizontalContentAlignment = HorizontalAlignment.Center };
        var list = new ListBox { Height = ItemHeight * 10, Padding = default };
        var values = new List<string>(); // 与列表同序：填在指令名后面的参数

        void Send(string text)
        {
            if (_vm.Run(aircraft, text).Ok) { Close(); return; }
            input.BorderBrush = Resource<IBrush>("Brush.Danger", Fallback);
            input.SelectAll();
        }
        void Pick() { if (list.SelectedIndex >= 0) Send($"{(heading ? verb : "A")} {values[list.SelectedIndex]}"); }

        void Fill()
        {
            list.Items.Clear();
            values.Clear();
            var current = 0;
            if (heading)
            {
                for (var h = 5; h <= 360; h += 5) { values.Add($"{h:000}"); AddItem($"{h:000}"); }
                var now = aircraft.AssignedHeadingMag ?? _vm.Sim.ToMagnetic(aircraft.HeadingTrue);
                current = ((int)Math.Round(now / 5) + 71) % 72;
            }
            else
            {
                var units = _vm.Sim.Units;
                var levels = Levels(units, _vm.Sim.Scenario.AirportElevationFt);
                foreach (var feet in levels) { values.Add(_vm.AltitudeText(feet)); AddItem(units.FormatAltitudeTag(feet)); }
                current = Enumerable.Range(0, levels.Count).MinBy(i => Math.Abs(levels[i] - aircraft.AssignedAltitudeFt));
            }
            list.SelectedIndex = current;
            Dispatcher.UIThread.Post(() =>
            {
                if (list.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault() is { } viewer)
                    viewer.Offset = new Vector(0, Math.Max(0, current - 4) * ItemHeight);
            }, DispatcherPriority.Loaded);
        }
        void AddItem(string text) => list.Items.Add(new ListBoxItem
        {
            Content = text, Height = ItemHeight, MinHeight = 0, Padding = default, FontFamily = Resource("Font.Mono", FontFamily.Default), FontWeight = FontWeight.Bold,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center
        });

        // 顶部：航向选转弯方向，高度换单位
        var top = new UniformGrid { Rows = 1, ColumnSpacing = 2 };
        if (heading)
            foreach (var (text, v) in new[] { ("左转", "TL"), ("最短", "FH"), ("右转", "TR") })
            {
                var button = new ToggleButton { Content = L.Short(text), IsChecked = v == verb, Padding = new Thickness(0, 4), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center };
                button.Click += (_, _) => { verb = v; foreach (var other in top.Children.OfType<ToggleButton>()) other.IsChecked = other == button; };
                top.Children.Add(button);
            }
        else
        {
            var unit = MenuButton(_vm.AltitudeUnit);
            unit.Click += (_, _) => { _vm.SwitchAltitudeUnitCommand.Execute(null); unit.Content = _vm.AltitudeUnit; Fill(); };
            top.Children.Add(unit);
        }
        var bottom = new UniformGrid { Rows = 1, ColumnSpacing = 2 };
        foreach (var (text, command) in heading ? new[] { ("保持", "PH"), ("恢复航路", "RR") } : [("许可进近", "CAPP")])
        {
            var button = MenuButton(L.Short(text));
            button.Click += (_, _) => Send(command);
            bottom.Children.Add(button);
        }

        input.TextChanged += (_, _) => input.ClearValue(Avalonia.Controls.Primitives.TemplatedControl.BorderBrushProperty);
        input.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || (input.Text ?? "").Trim() is not { Length: > 0 } typed) return;
            e.Handled = true;
            Send(!heading && typed.Equals("CA", StringComparison.OrdinalIgnoreCase) ? "CAPP" : $"{(heading ? verb : "A")} {typed}");
        };
        list.Tapped += (_, e) => { if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(true) is not null) Pick(); };
        list.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Pick(); e.Handled = true; } };

        var content = new Border
        {
            Width = MenuWidth, Padding = new Thickness(4), BorderThickness = new Thickness(1),
            Background = Resource<IBrush>("Brush.Bg.App", Brushes.Black), BorderBrush = Resource<IBrush>("Brush.Border.Control", Fallback),
            Child = new StackPanel { Spacing = 3, Children = { new TextBlock { Classes = { "callsign" }, Text = aircraft.Callsign, HorizontalAlignment = HorizontalAlignment.Center }, top, input, list, bottom } }
        };
        content.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (e.GetCurrentPoint(content).Properties.PointerUpdateKind == PointerUpdateKind.MiddleButtonPressed) { Close(); e.Handled = true; }
        }, RoutingStrategies.Tunnel);
        content.AddHandler(InputElement.KeyDownEvent, (_, e) => { if (e.Key == Key.Escape) { Close(); e.Handled = true; } }, RoutingStrategies.Tunnel);

        _popup.Child = content;
        _popup.PlacementRect = at;
        _popup.IsOpen = true;
        Fill();
        Dispatcher.UIThread.Post(() => input.Focus(), DispatcherPriority.Loaded);
    }

    private static Button MenuButton(string text) => new()
    {
        Content = text, Padding = new Thickness(0, 4), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center
    };

    /// <summary>从高到低。英尺与 can-sector 相同：18000 以下每 500，41000 以下每 1000，再往上每 2000；其他单位按各自的高度层。</summary>
    internal static List<double> Levels(IUnitSystem units, double elevationFt)
    {
        var levels = new List<double>();
        if (units.AltitudeUnit == FeetKnots.Instance.AltitudeUnit)
            for (double feet = 500; feet <= 59000; feet += feet < 18000 ? 500 : feet < 41000 ? 1000 : 2000) levels.Add(feet);
        else
            for (double feet = 0, next; levels.Count < 200 && (next = units.StepAltitude(feet, 1)) > feet + 1 && next <= 60000; feet = next) levels.Add(next);
        levels.RemoveAll(feet => feet <= elevationFt);
        levels.Reverse();
        return levels;
    }

    private static T Resource<T>(string key, T fallback) => Application.Current?.TryFindResource(key, out var value) == true && value is T found ? found : fallback;
}
