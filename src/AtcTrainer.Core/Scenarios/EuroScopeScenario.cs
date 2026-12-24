using AtcTrainer.Core.Nav;

namespace AtcTrainer.Core.Scenarios;

/// <summary>EuroScope sweatbox 剧本（.txt）读写。</summary>
public static class EuroScopeScenario
{
    /// <summary>读不到文件时抛 IOException；内容问题只进 Warnings。</summary>
    public static Scenario Load(string path) => Parse(TextFile.Read(path), Path.GetFileNameWithoutExtension(path));

    public static Scenario Parse(string text, string name = "") => new EuroScopeScenarioReader().Read(text, name);

    /// <summary>先写临时文件再替换，写到一半出错不会毁掉原剧本。</summary>
    public static void Save(Scenario scenario, string path)
    {
        var temp = path + ".tmp";
        File.WriteAllText(temp, Write(scenario), new System.Text.UTF8Encoding(false));
        File.Move(temp, path, true);
    }

    public static string Write(Scenario scenario) => EuroScopeScenarioWriter.Write(scenario);
}
