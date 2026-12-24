using Avalonia;
using Avalonia.Media;

namespace AtcTrainer;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args) => BuildAvaloniaApp()
        .StartWithClassicDesktopLifetime(args);

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            // Linux（X11 / XWayland）：固定 WM_CLASS，窗口管理器按它匹配窗口规则（见 contrib/niri）；
            // 不接入 X 会话管理，少依赖一个 libSM，最小化安装的系统上也能启动
            .With(new X11PlatformOptions { WmClass = "can-atc-trainer", EnableSessionManagement = false })
            // 界面字体列表里没有的字（中文、✓ ↑ ↓ ⋯ ● ▲ 等符号）按这里的顺序找字体，
            // 各平台都能找到同一类字体，不会出现方块或忽大忽小
            .With(new FontManagerOptions { FontFallbacks = FontFallbacks })
            .LogToTrace();

    private static readonly FontFallback[] FontFallbacks =
    [
        // 中文：Windows / macOS / Linux 常见的黑体
        new() { FontFamily = new FontFamily("Microsoft YaHei UI") },
        new() { FontFamily = new FontFamily("PingFang SC") },
        new() { FontFamily = new FontFamily("Hiragino Sans GB") },
        new() { FontFamily = new FontFamily("Noto Sans CJK SC") },
        new() { FontFamily = new FontFamily("Noto Sans SC") },
        new() { FontFamily = new FontFamily("Source Han Sans SC") },
        new() { FontFamily = new FontFamily("WenQuanYi Micro Hei") },
        // 符号
        new() { FontFamily = new FontFamily("Segoe UI Symbol") },
        new() { FontFamily = new FontFamily("Apple Symbols") },
        new() { FontFamily = new FontFamily("DejaVu Sans") },
        new() { FontFamily = new FontFamily("Noto Sans Symbols 2") },
        new() { FontFamily = new FontFamily("Noto Sans Symbols") },
    ];
}
