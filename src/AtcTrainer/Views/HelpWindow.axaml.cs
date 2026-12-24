using AtcTrainer.Core.Commands;
using Avalonia.Controls;
using Avalonia.Input;

namespace AtcTrainer.Views;

public sealed record HelpRow(string Category, string Usage, string Aliases, string Description);

/// <summary>由已登记的指令生成，插件加的指令也会出现。</summary>
public partial class HelpWindow : Window
{
    private readonly List<HelpRow> _rows = [];

    public HelpWindow() => InitializeComponent();

    public HelpWindow(IReadOnlyList<Command> commands) : this()
    {
        _rows.AddRange(commands.GroupBy(c => c.Category).SelectMany(g => g)
            .Select(c => new HelpRow(c.Category, c.Usage, string.Join(" ", c.Names.Skip(1)), c.Description)));
        List.ItemsSource = _rows;
        Search.TextChanged += (_, _) =>
        {
            var q = Search.Text?.Trim() ?? "";
            List.ItemsSource = _rows.Where(r => $"{r.Category} {r.Usage} {r.Aliases} {r.Description}".Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        };
        Opened += (_, _) => Search.Focus();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { Close(); e.Handled = true; }
        base.OnKeyDown(e);
    }
}
