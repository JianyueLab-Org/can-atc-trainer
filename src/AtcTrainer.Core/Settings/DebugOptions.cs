using System.Reflection;
using System.Text.Json;
using AtcTrainer.Core.Util;

namespace AtcTrainer.Core.Settings;

/// <summary>
/// 调试模式：允许自定义 FSD 服务器地址。程序目录下的 can-atc-trainer.debug.json 优先
/// （{"show_server_endpoints": true/false}）；没有这个文件时，非 dotnet publish 的编译默认打开，发布版默认关闭。
/// </summary>
public sealed record DebugOptions(bool ShowServerEndpoints)
{
    public const string FileName = "can-atc-trainer.debug.json";

    /// <summary>编译时写进程序集的默认值，见 AtcTrainer.Core.csproj。</summary>
    public static bool BuildDefault { get; } = typeof(DebugOptions).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>().Any(a => a is { Key: "CanDebugDefault", Value: "true" });

    public static DebugOptions Load(string? directory = null) => Load(directory ?? AppPaths.ProgramDirectory, BuildDefault);

    internal static DebugOptions Load(string directory, bool buildDefault)
    {
        var path = Path.Combine(directory, FileName);
        try
        {
            if (!File.Exists(path)) return new(buildDefault);
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            // 文件在但没写明 true，一律当作关闭
            return new(document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("show_server_endpoints", out var value) && value.ValueKind == JsonValueKind.True);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.For("debug-options").Warning($"cannot read debug options: {e.Message}");
            return new(false);
        }
    }
}
