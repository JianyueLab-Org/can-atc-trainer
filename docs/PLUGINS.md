# 插件

插件是一个 .NET 程序集，放在程序目录的 `Plugins/<目录>/` 里，旁边有 `plugin.json`：

```json
{ "id": "my-plugin", "name": "我的插件", "version": "1.0.0", "apiVersion": 1,
  "entry": "MyPlugin.dll", "type": "MyPlugin.Plugin", "description": "说明" }
```

自己安装的插件默认不启用，在 设置 → 插件 里勾选后立即生效。随程序分发的“公制单位”会自动启用一次，手动关掉后保持关闭。插件与主程序同权限运行，只启用信得过的来源。

```csharp
using AtcTrainer.Core.Commands;
using AtcTrainer.Core.Plugins;

namespace MyPlugin;

public sealed class Plugin : IAtcPlugin
{
    public void Initialize(IPluginHost host)
    {
        // 单位制：实现 IUnitSystem
        // host.AddUnitSystem(new MyUnits());

        // 指令：命令行、频率文字和指令表都能用
        host.AddCommand(new Command(["VMC"], "VMC", "报告目视气象条件",
            c => CommandResult.Success($"{c.Aircraft!.Callsign} 目视气象条件")));

        // 选中航空器面板上的按钮
        host.AddAircraftAction("降到最低引导高度", a => host.Sim.Execute(a, "A 3000FT"));
    }

    public void Dispose() { }
}
```

- 项目引用 `AtcTrainer.Core` 时设 `Private="false" ExcludeAssets="runtime"`，运行时用主程序那一份。可参考 `plugins/MetricUnits`。
- 指令与已有指令重名会加载失败。
- 仿真内部永远是英尺和节，单位制只影响显示和输入。主程序只自带 `ft-kt`（默认显示）；“公制单位”插件提供 `m-kmh`、`m-kt`、`ft-kmh`。
- 界面分别切换高度和速度单位时，按 `AltitudeUnit` 和 `SpeedUnit` 找对应的单位制，所以每种组合都要注册，字符串要完全一致：`FT`、`M`；`KT`、`KM/H`。
- 面板按钮用 `FormatAltitude` + `AltitudeUnit` 拼指令（速度同理），`TryParseAltitude` 必须能还原。写明单位的输入按所写单位理解，与当前显示单位无关。
- 所有回调都在界面线程，不要阻塞。自己订阅的 `host.Sim` 事件要在 `Dispose` 里退订。
