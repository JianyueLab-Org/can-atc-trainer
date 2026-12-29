using System.Globalization;

namespace AtcTrainer;

/// <summary>
/// 界面语言。源文字是中文，英文按原文查 Data/en.txt（一行一条：中文、制表符、英文，换行写 \n）；查不到就显示中文。
/// 带内插的文字用 <see cref="F"/>，表里写 {0}、{1:0.0} 这样的占位。
/// 静态字段、指令登记等只执行一次的地方要存中文原文，到显示时再 <see cref="T"/>。
/// </summary>
public static class L
{
    private static readonly Lazy<Dictionary<string, string>> Table = new(Load);
    private static volatile bool _english;

    /// <summary>true = 英文。只在界面线程改。</summary>
    public static bool English
    {
        get => _english;
        set { if (_english == value) return; _english = value; Changed?.Invoke(); }
    }

    public static event Action? Changed;

    internal static IReadOnlyDictionary<string, string> Entries => Table.Value;

    public static string T(string text) => _english && Table.Value.TryGetValue(text, out var english) ? english : text;

    /// <summary>按钮等窄处用的文字：表里有“~原文”就用那条短的，否则同 <see cref="T"/>。</summary>
    public static string Short(string text) => _english && Table.Value.TryGetValue("~" + text, out var english) ? english : T(text);

    public static string F(FormattableString text) => string.Format(CultureInfo.CurrentCulture, T(text.Format), text.GetArguments());

    private static Dictionary<string, string> Load()
    {
        var table = new Dictionary<string, string>(StringComparer.Ordinal);
        using var stream = typeof(L).Assembly.GetManifestResourceStream("en.txt")!;
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
            if (line.Split('\t') is [var key, var value]) table[key.Replace("\\n", "\n")] = value.Replace("\\n", "\n");
        return table;
    }
}
