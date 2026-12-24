using System.Reflection;

namespace AtcTrainer.Core.Util;

/// <summary>
/// 文件放在哪，规则与 can-pilot-client 相同：设置和日志跟着程序目录走；程序目录不可写，或从 macOS 的
/// .app 包运行时，放到系统的本地应用数据目录（Windows 是 %LOCALAPPDATA%\CAN ATC Trainer）。
/// </summary>
public static class AppPaths
{
    public const string AppName = "CAN ATC Trainer";
    private static string? _dataDirectory;

    public static string ProgramDirectory => AppContext.BaseDirectory;
    public static string DataDirectory => _dataDirectory ??= ChooseDataDirectory(ProgramDirectory);
    public static string SettingsFile => Path.Combine(DataDirectory, "atc-trainer-settings.json");

    /// <summary>版本号，不带构建元数据。</summary>
    public static string Version { get; } =
        (typeof(AppPaths).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0").Split('+')[0];

    /// <summary>测试用，或由启动参数指定数据目录。</summary>
    public static void OverrideDataDirectory(string directory)
    {
        Directory.CreateDirectory(directory);
        _dataDirectory = directory;
    }

    private static string ChooseDataDirectory(string program)
    {
        var inMacBundle = OperatingSystem.IsMacOS() &&
            Path.TrimEndingDirectorySeparator(program).EndsWith(".app/Contents/MacOS", StringComparison.OrdinalIgnoreCase);
        if (!inMacBundle && IsWritable(program)) return program;
        var fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppName);
        Directory.CreateDirectory(fallback);
        return fallback;
    }

    private static bool IsWritable(string directory)
    {
        try
        {
            var probe = Path.Combine(directory, $".write-test-{Environment.ProcessId}");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
