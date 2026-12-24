# CAN 教员台（ATC Trainer）

管制训练用的模拟机组控制台：打开 EuroScope sweatbox 剧本，在雷达图、面板或命令行上控制每架机的航向、高度、速度、航路和进近，并可把机组连到 CAN 的 FSD，让学员用自己的雷达客户端管制。

C# / .NET 10 / Avalonia 12，可在 Windows、macOS、Linux 上编译。

## 运行

```bash
dotnet run --project src/AtcTrainer
dotnet test
dotnet publish src/AtcTrainer -c Release -r win-x64 --self-contained -o out/win-x64
```

第一次使用：点“剧本”打开 `.txt`，按空格开始。底图和航路点会自动取自管制客户端（见下）。没有自己的剧本可以先开“演示剧本”。

## 导航数据和底图

教员台读取 [can-controller-client](https://github.com/JianyueLab-Org/can-controller-client) 的数据，不需要 EuroScope：

- `Files/NavData`：航路点、机场跑道、航路代号、进离场程序及过点高度、磁差。
- `Files/Profiles/<情报区>`：底图、机场地面图、滑行道名和机位号。按剧本的机场自动选。

程序会从自己所在目录往上找 `can-controller-client`；找不到时在“设置 → 仿真”指定目录。NavData 不得再分发，所以不随本程序附带。

仍可用“扇区”菜单打开 `.sct`（同名 `.ese` 一并读取），扇区里没有的点从 NavData 补。航路里找不到的点会在雷达图下方提示，飞机跳过它直飞下一点。

## 操作

| 方式 | 说明 |
|---|---|
| 雷达图 | 左键点选；**从航空器拖出引导线**下达航向，落在航路点上则直飞；拖空白处或按住右键拖动平移，滚轮缩放，双击居中 |
| 右侧面板 | 航向、高度、速度的当前值 → 目标值，可输入或逐档加减；直飞、等待、盘旋、ILS、复飞、应答机 |
| 命令行 | `FH 090, A 120, S 250`；开头写部分呼号可换目标：`3396 FH 090`。直接打字即可，不用先点输入框 |
| 快捷键 | 空格 开始/暂停，Alt+1~4 跳到航向/高度/速度/直飞，↑↓ 历史，Esc 取消，F1 指令表，F5 全部入画，Ctrl+O / Ctrl+S |

全部指令见程序内“指令表”（F1），插件加的指令也会列在里面。

### ATCTrainer 的指令

原来的写法大多可以直接用，如 `CM 240`、`SPD 210 P1`、`CAPP 36L`、`JFAC`、`CFIX CCC 120 250`、`AT MINNK FH 030`、`WAIT 120 ...`、`ELD 36L`、`TG`、`LUAW`、`CTO 240`、`ADD I L J 36L 20 *CCA`。要注意的几处：

- `CAPP` 是许可进近，取消进近用 `XAPP`。
- `PH` 在地面是进跑道等待，在空中是保持航向；`HOLD` 在地面是停住。
- `CTO 240` 的三位数是离场航向，高度写 `5900` 或 `FL120`。
- `C` / `D` 会检查方向，`CM` / `DM` 不分升降；`A` 是改高度，不是接受移交。
- `P` 是暂停，`U` 是继续。

不支持的会说明原因：滑行道相关（`EXIT`、`EL`、`LAHSO`、按滑行道名滑行、停机位，没有滑行路网）、直升机、`JAWY`，以及移交、航迹、进程单等管制席位操作（教员台只以机组身份连线）。

### 自动

选中航空器后在“自动”一栏开关，或用指令；列表上方的“全部自动”作用于所有进场航空器。

| 指令 | 作用 |
|---|---|
| `AD [高度]` | 自动下高：按到跑道的距离选下降点，遵守程序过点高度，缺省下到标高 + 3000 英尺 |
| `AS` | 自动减速：40 海里内按距离减速 |
| `AAP [跑道]` | 自动进近：飞完航路后自己截获 ILS |
| `AUTO` / `AUTOALL` | 以上全部，单架 / 所有进场机 |
| `DVIA [高度]` / `CVIA [高度]` | 按程序过点高度下降 / 上升 |

加 `OFF` 关闭（`AAP` 用 `XAPP`）。直接下新的高度或速度指令也会接管对应的自动项。

### 高光

与管制客户端一致：选中的航空器有八角框；新指令高度在标牌里变亮白，改平后熄灭。中键点航空器可手动开关。

## 剧本

读写 EuroScope sweatbox 的 `.txt`：`ILS`、`AIRPORT_ALT`、`PERFAC/PERFLINE`、`@N`、`$FP`、`$ROUTE`、`START`、`DELAY`、`REQALT`、`SIMDATA` 等；不解释的行原样保留。“另存局面”把当前态势存成同样格式的剧本。

`CONTROLLER` 行（虚拟管制席位）会读取并保留，但目前不会连到服务器。

## 联网

连接方式与 can-pilot-client 相同，每架机是一条飞行员连接。服务器限制登录频率，约 1.2 秒上线一架。

- 密码默认只在内存里；勾选“记住密码”后存进系统凭据库（Windows 凭据管理器 + DPAPI、macOS 钥匙串、Linux Secret Service），不写进配置文件。
- 设了“文字指令频率”后，管制席位在该频率发 `CCA3396 FH 090`（或私聊该机）即可控制机组，机组也在该频率复诵。留空则不接受文字指令。

### 调试模式（自定义服务器）

不是 `dotnet publish` 出来的编译默认打开，设置里可填任意 FSD 地址；发布版默认关闭，只能选公共列表里的服务器。程序目录下放 `can-atc-trainer.debug.json` 可强制开关：

```json
{ "show_server_endpoints": true }
```

发布时不要用 `--no-build`，否则会带上调试编译的默认值。

## 插件

默认只有英尺和节。自带的“公制单位”插件随程序分发并默认启用，提供米（中国 RVSM 高度层）和公里每小时；工具栏的两个按钮分别切换高度和速度单位，旁边的列表直接选组合。写法见 [docs/PLUGINS.md](docs/PLUGINS.md)。

## 数据来源

机型性能：[euroscope-performance-data](https://github.com/vatsimnetwork/euroscope-performance-data)，MIT，Copyright (c) 2023 VATSIM Inc。
