using System.Text.RegularExpressions;
using AtcTrainer.Core.Sim;

namespace AtcTrainer.Tests;

/// <summary>只查英文表，不切换语言：L.English 是全局的，会影响同时跑的其他测试。</summary>
public partial class LanguageTests
{
    [GeneratedRegex(@"\{\d+[^}]*\}")] private static partial Regex Placeholder();
    [GeneratedRegex(@"\p{IsCJKUnifiedIdeographs}")] private static partial Regex Han();

    [Fact]
    public void EveryEntryKeepsItsPlaceholders()
    {
        Assert.True(L.Entries.Count > 600);
        foreach (var (chinese, english) in L.Entries)
            Assert.Equal(Placeholder().Matches(chinese).Select(m => m.Value).Order(), Placeholder().Matches(english).Select(m => m.Value).Order());
    }

    [Fact]
    public void EveryCommandIsTranslated()
    {
        var missing = new SimEngine().Commands.All.SelectMany(c => new[] { c.Category, c.Usage, c.Description })
            .Where(text => Han().IsMatch(text) && !L.Entries.ContainsKey(text)).Distinct();
        Assert.Empty(missing);
    }

    /// <summary>源码里 L.T("…") 和 {views:T '…'} 的原文都要在英文表里。</summary>
    [Fact]
    public void EveryPlainTextInTheSourceIsTranslated()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "CanAtcTrainer.slnx"))) root = Path.GetDirectoryName(root.TrimEnd('\\', '/'))!;
        var missing = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".cs") || f.EndsWith(".axaml"))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .SelectMany(f => Source().Matches(File.ReadAllText(f)))
            .Select(m => (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value.Replace("&#10;", "\n")).Replace("\\n", "\n").Replace("\\\\", "\\"))
            .Where(text => Han().IsMatch(text) && !L.Entries.ContainsKey(text)).Distinct();
        Assert.Empty(missing);
    }

    [GeneratedRegex("""L\.T\("([^"]*)"\)|\{views:T '([^']*)'\}""")] private static partial Regex Source();
}
