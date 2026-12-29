# CLAUDE.md

CAN 教员台：Avalonia 12.1 + .NET 10。用户用中文交流；界面源文字是中文，可切换英文。

- `src/AtcTrainer.Core`：仿真、指令、剧本、扇区、插件接口、FSD、设置，不引用界面库。
- `src/AtcTrainer`：界面。`Styles/Theme/*` 源自 can-client-ui-main（圆角改为直角，另加 `Brush.Scope.*`），颜色只写在 `Tokens.axaml`。
- `plugins/MetricUnits`：自带公制插件，编译时复制到输出目录 `Plugins/`，默认启用（只自动启用一次，用户关掉后不再打开）。

## 约定（用户要求，不要回退）

- 默认只有 FT 和 KT，其他单位制只能由插件提供；内部永远是英尺和节。
- 不照抄 ATCTrainer；兼容 EuroScope sweatbox 剧本。
- FSD 连接方式和密码保存方式与 can-pilot-client 一致：密码只进系统凭据库，不写 JSON、日志。
- 调试模式可自定义服务器：非 publish 编译默认开，publish 默认关。
- 界面直角、深色、紧凑，无系统标题栏。

- 高度、速度、升降率、马赫数不设上下限，不按机型性能或机场标高拒绝，也不悄悄改小：教员填多少就飞多少。
- 以后淘汰 EuroScope：导航数据和底图以 can-controller-client（`ControllerClientFolder`、`NavDataFolder`、`ControllerProfile`）为主，`.sct` 只是可选。NavData 不得再分发，不要放进仓库或安装包。
- 连正式服务器不要拦截、不要反复提醒。

## 结构要点

- 界面文字一律写中文原文并过 `L.T("…")` / `L.F($"…")` / XAML `{views:T '…'}`，同时在 `Core/Data/en.txt` 加一行英文（制表符分隔）；指令登记、常量存原文，显示时再 `L.T`。窄按钮放不下时另加一行 `~原文` 作短文字。
- 按钮、命令行、频率文字、插件都经 `SimEngine.Execute(aircraft, text)`；新功能先做成指令，再让按钮发指令文字。
- `SimEngine` 单线程，只在界面线程用；`FsdLink` 的事件来自后台线程，要切回界面线程。
- 磁差：真 = 磁 + 磁差（.sct 里西偏为正，载入时已取反）。
- 频率留空时不接受任何文字指令（含私聊），否则服务器上任何席位都能操纵机组。
- ATCTrainer 的指令名和含义要兼容（`BuiltInCommands.Classic.cs`）：`CAPP` = 许可进近，取消是 `XAPP`；做不到的写进 `Unsupported` 并说明原因。
- 预检（Validate）不要依赖同一批前面指令的结果，如“点是否在前方”，留到执行时判断。
- 下降：没有指定升降率时不陡于 3 度，要减速就减半；平飞和下降时自动速度只减不增（`Pilot.CarriedIas`），剧本给的初速要保持。PERFLINE 的升降率是上限。
- 自动项（AD / AS / AAP，`SimEngine.Auto.cs`）只下不上，手动指令一律优先并关闭对应自动项。
