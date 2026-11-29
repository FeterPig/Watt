# Watt — 外设电量悬浮窗

当前版本：**2.4.0**

Windows 11 托盘小工具：左键点击托盘图标，在屏幕右下角弹出一块干净的悬浮窗，显示当前已连接外设（键盘、鼠标、蓝牙耳机等）的电量。开机自启，常驻托盘，不占任务栏。

![Watt 悬浮窗（浅色）](docs/images/panel-light.png)

## 功能

- **开机自启**：安装时注册当前用户登录自启（`HKCU\...\Run`），无管理员权限。
- **托盘常驻**：左键托盘图标切换悬浮窗；右键有五项：`打开插件目录`、`开机自启`、`详细模式`、`恢复已隐藏设备`（仅在有隐藏设备时可用）、`退出 Watt`。图标会自动固定到**一级通知区域**（与输入法、网络、音量平级），不会藏进 `^` 溢出区。
- **悬浮窗**：右下角浮层，随内容自适应高度；设备较多时列表内部滚动，不会把面板顶出屏幕；点击别处或按 `Esc` 关闭。
- **手动刷新**：悬浮窗右上角有圆形刷新按钮，点击后重新扫描设备并重新加载当前设备列表；插件明确报告为未连接的缓存设备会从列表中清除，未实现连接状态的旧插件保持原缓存行为。按钮旁会短暂显示「刷新中…」/「已刷新」反馈。
- **设备管理**：左上角铅笔按钮进入改名模式，设备名变成可编辑文本框，回车或失焦保存；每行末尾的叉号可把该设备从面板移除。改名和隐藏都会持久化到 `%LOCALAPPDATA%\Watt\devices.json`，重启后仍生效。误删的设备可从托盘右键菜单的 `恢复已隐藏设备` 找回。
- **BLE 计数保护**：部分蓝牙设备把 Battery Level 特征实现成“每次读取 +1”的计数器（已确认 EWEADN X23 Pro）；BLE 插件会识别连续递增，对这类设备优先读取 Windows GATT 缓存（与系统设置页一致），缓存不可用时再回退并用识别前的基线兜底。状态文件为 `%LOCALAPPDATA%\Watt\ble-battery-guard.txt`，删除后可重新学习。
- **插件化电量来源**：每种读取方式都是独立插件 DLL，宿主并行调度、统一缓存与合并；默认内置 Windows 标准蓝牙与 BLE GATT 两种来源。未适配设备可按 [插件开发文档](docs/plugins.md) 写一个 DLL 放入 `plugins` 或 `%LOCALAPPDATA%\Watt\plugins`，无需改主程序。
- **插件面板组件**：插件可以在面板里添加开关、下拉、滑块、按钮和只读文本，用来查看和修改外设配置（回报率、灯效等）。组件随每次刷新一起更新；操作后界面立刻响应，并在插件指定的延迟后自动刷新一次以确认设备的真实状态。见 [插件开发文档第 14 节](docs/plugins.md#14-面板组件)。
- **简约 / 详细模式**：托盘右键菜单的 `详细模式` 是一个勾选项。不勾选（默认）是简约模式，面板只有电量列表，宿主也不会读写任何插件组件；勾选后是详细模式，面板同时显示插件注册的组件。切换立即生效，选择保存在 `%LOCALAPPDATA%\Watt\devices.json`，重启后保持。
- **休眠保留**：外设休眠、暂时不响应或蓝牙耳机断开时，悬浮窗保留最后一次读到的电量并继续显示该设备；设备被拔除/取消配对后才移除；应用重启也会从本地缓存恢复。
- **系统原生观感**：图标使用 Windows 11 自带的 Segoe Fluent Icons 线性图标；托盘图标为自绘黑色线稿（深色任务栏自动切换白色），透明背景。
- **跟随主题**：悬浮窗与托盘图标自动跟随系统浅色/深色模式。
- **克制的细节**：电量 ≤ 15% 时数字变红，充电时显示小闪电；除此之外没有任何标语、提示、标签或二级菜单。

| 深色模式 | 无设备时 |
| --- | --- |
| ![深色](docs/images/panel-dark.png) | ![空状态](docs/images/panel-empty.png) |

托盘图标（16 / 20 / 24 px，浅色与深色任务栏实拍）：

![托盘图标](docs/images/tray-icons.png)

### 内置电量插件

| 插件 Id | 优先级 | 超时 | 写设备 | 数据来源 |
| --- | --- | --- | --- | --- |
| `windows-aep` | 10 | 3000 ms | 否 | Windows 蓝牙 AEP 属性（`System.Devices.BatteryLife` / `BatteryPlusCharging`），并对经典蓝牙耳机回退读取 HFP 设备节点电量 |
| `ble-gatt` | 5 | 6000 ms | 否 | 已连接 BLE 设备的标准 Battery Service（`0x180F / 0x2A19`）；连接状态下 GATT 新读数优先于 Windows AEP 缓存 |

优先级数字越小越优先；第三方插件建议使用 ≥ 60，避免覆盖内置来源。厂商私有协议（2.4G dongle、厂商 HID 协议、厂商查询帧等）默认不内置，需要时通过插件扩展。

## 工作原理

```
              ┌──────────────────────────────┐
              │  PluginHost                  │
              │  <app>\plugins\*.dll         │
              │  %LOCALAPPDATA%\Watt\plugins │
              │  --plugin-dir <dir>          │
              └──────────────┬───────────────┘
                             │ 加载 IBatteryPlugin
                             ▼
┌───────────┐      并行调用、按超时回收      ┌────────────────────┐
│ 键盘/鼠标 │ ◄────────────────────────────► │  BatteryService    │
│ 耳机/接收器│       PluginReadResult         │  60 秒扫描一次      │
└───────────┘                                └─────────┬──────────┘
                                                       │ 合并 / 去重 / 缓存
                                                       ▼
                                             ┌────────────────────┐
                                             │  LastKnownStore    │
                                             │  last-known.json   │
                                             └─────────┬──────────┘
                                                       │ 设备列表
                                                       ▼
                                             ┌────────────────────┐
                                             │  托盘 + 悬浮窗 UI   │
                                             └────────────────────┘
```

### 插件加载

- `<安装目录>\plugins`：内置插件；
- `%LOCALAPPDATA%\Watt\plugins`：第三方插件（升级/重装 Watt 不会覆盖）；
- `--plugin-dir <dir>`：开发/测试时临时追加；
- 按目录顺序加载，同一插件 Id 后加载的覆盖先加载的；加载失败的 DLL 只记录错误，不影响主程序和其他插件；
- 插件实例在进程内运行，随 Watt 退出而结束；当前**没有热加载**，替换 DLL 后必须重启 Watt。

### 一次扫描

1. `BatteryService` 在启动时立即扫描一次，之后每 **60 秒**扫描一次；打开悬浮窗时如果距上次刷新超过 10 秒也会触发一次；
2. 所有插件**并行**执行 `ReadAsync`，每个插件最多等待其 `SuggestedTimeoutMs`（宿主限制在 500–15000 ms）；
3. 插件返回 `PluginReadResult`：
   - `Absent()`：传输不存在（接收器拔出、蓝牙关闭等）。连续 **3 次** absent 后，宿主删除该插件名下的缓存设备；
   - `Observed(devices)`：传输在线。带电量的是新读数，写入缓存；`BatteryPercent = null` 表示“设备在但暂时没读数”，宿主用最后一次缓存值保留这一行；
   - 超时/异常：保留该插件此前的缓存行，且**不**计入 absent（慢设备不等于被拔掉）。
4. 宿主按规范化蓝牙地址或设备名称合并多个来源的结果；同一设备有多个来源时，Priority 小的优先；新读数优先于旧缓存；最后按设备类型/名称排序输出给界面；
5. 只有能拿到电量（新读数或缓存）的设备才会显示。

### 持久化

| 路径 | 内容 |
| --- | --- |
| `%LOCALAPPDATA%\Watt\last-known.json` | 最后一次成功读到的电量，保留 30 天；应用重启后仍可显示休眠设备 |
| `%LOCALAPPDATA%\Watt\plugin-data\<plugin-id>\` | 插件自己的可写数据目录（可选） |
| `<Watt 安装目录>\watt-startup.log` | 运行日志、插件加载/错误日志；超过 1 MB 时轮换为 `watt-startup.log.1` |

## 安装

要求：Windows 11 x64，自带 .NET Framework 4.8 即可运行，无需安装任何运行时，**不需要管理员权限**。

从发布页下载并解压后，一级目录只有安装程序 `Watt.Setup.exe`、`README.md`、`docs\` 和主程序目录 `app\`。主程序及附属 DLL、插件都在 `app\` 下，请通过 `Watt.Setup.exe` 安装，不要直接双击 `app\Watt.exe`。安装不需要 PowerShell，也不修改执行策略。

最直接的方式是双击 `Watt.Setup.exe`，在控制台菜单中选择：

```
1. 安装 / Install
2. 卸载 / Uninstall
0. 退出 / Exit
```

`Watt.Setup.exe` 会：

- 复制程序运行时文件到 `%LOCALAPPDATA%\Programs\Watt\`（含 `plugins\`）；
- 注册开机自启（`HKCU\Software\Microsoft\Windows\CurrentVersion\Run` 的 `Watt` 值）；
- 创建开始菜单快捷方式 `Watt.lnk`；
- 启动 Watt。

需要命令行/自动化时可以直接运行 `Watt.Setup.exe install` 并附加参数，例如 `Watt.Setup.exe install --no-start`、`Watt.Setup.exe install --install-dir D:\Apps\Watt`。

卸载可以双击 `Watt.Setup.exe` 选择「2. 卸载」，或运行 `Watt.Setup.exe uninstall`。

之后每次登录 Windows，Watt 会自动出现在托盘。第三方插件放在 `%LOCALAPPDATA%\Watt\plugins\` 即可，不需要改安装目录；如果放在安装目录的 `plugins\`，升级时会保留这些额外 DLL，卸载时才会删除。

## 使用

- **左键**托盘图标：显示 / 隐藏悬浮窗。
- **点击悬浮窗以外**或按 `Esc`：关闭悬浮窗。
- **右键**托盘图标：打开插件目录、勾选/取消「开机自启」、勾选/取消「详细模式」（是否在面板显示插件组件），或「退出 Watt」。打开的是当前安装目录下的 `plugins\`，自用插件和内置插件都在这里。
- **铅笔**（窗口左上角）：切换设备名编辑模式；输入后按回车或移开焦点保存，按 `Esc` 撤销当前行，再点铅笔退出。
- **叉号**（每行末尾）：把该设备从面板移除；设备仍会被后台读取，但不会再显示，重启后依然隐藏。
- 悬浮窗打开时会自动刷新一次电量；后台每 60 秒静默扫描，不弹窗、不打扰。

## 卸载

在解压后的发行版目录中双击 `Watt.Setup.exe`，选择「2. 卸载」，或在命令提示符中执行：

```cmd
Watt.Setup.exe uninstall
```

会停止进程、删除自启项、删除开始菜单快捷方式、`%LOCALAPPDATA%\Programs\Watt`，以及 `%LOCALAPPDATA%\Watt` 下的缓存、设备改名/隐藏记录和第三方插件数据。确认提示可以输入 `y`；非交互场景使用 `Watt.Setup.exe uninstall --yes --keep-data` 保留缓存与用户插件。

卸载前会校验目标目录确实是 Watt 安装（默认目录或包含 `Watt.exe` / 插件契约的目录）。`--install-dir` 指向普通文件夹、发行版目录或其 `app\` 子目录时会拒绝删除并以退出码 `3` 结束；自启项如果指向另一个 Watt 副本也会保留。目标路径不存在时不会停止正在运行的 Watt，也不会删除共享的 `%LOCALAPPDATA%\Watt` 数据。`Watt.Setup.exe --version` 可打印安装器版本。

## 从源码构建

需要 .NET SDK 9 与 Windows 10/11 SDK 的 `Windows.winmd`（默认查找
`C:\Program Files (x86)\Windows Kits\10\UnionMetadata\10.0.26100.0\Windows.winmd`，
可用 `-p:WinmdPath=...` 覆盖）。构建完全离线，不需要 NuGet，也不使用 PowerShell：

```cmd
cd watt
build.cmd
```

运行后会提示输入本次发布版本，例如：

```text
[build] Enter the release version, for example 2.3.0:
Version: 
```

版本号只用于本次构建，不写死在 `build.cmd` 中；也可以非交互执行 `build.cmd 2.3.0`。输入的版本会同时写入主程序、安装器（`Watt.Setup.exe --version` / 横幅）、发行目录和 zip 名称。

`build.cmd` 会依次构建：

- `src/Watt`（宿主）；
- `src/Watt.Setup`（安装/卸载程序）；
- `src/Watt.Plugin.Contracts`、`src/Watt.Plugin.Support`（插件 SDK）；
- `src/Watt.Plugins.*`（内置插件）；
- `plugins/*`（随发行版附带的设备插件，每个子目录一个同名工程）；
- 把完整发行版汇总到带版本号的目录，并生成 zip：

```
dist\Watt-2.3.0-win-x64\
├─ Watt.Setup.exe              # 一级目录：安装/卸载程序，避免误操作
├─ README.md
├─ docs\
└─ app\                        # 二级目录：主程序及其附属文件
   ├─ Watt.exe
   ├─ Watt.exe.config
   ├─ Watt.Plugin.Contracts.dll
   ├─ Watt.Plugin.Support.dll
   └─ plugins\
      ├─ Watt.Plugins.Windows.dll
      ├─ Watt.Plugins.BleGatt.dll
      ├─ Watt.Plugin.IncottG24.dll
      └─ Watt.Plugin.VgnV98Pro.dll
```

构建完成后双击 `dist\Watt-2.3.0-win-x64\Watt.Setup.exe`，选择「1. 安装」：

```cmd
cd dist\Watt-2.3.0-win-x64
Watt.Setup.exe
```

仓库根目录只负责构建，不包含安装/卸载入口；安装和卸载程序只存在于构建产物目录中。更详细的构建/安装/卸载说明见 [docs/install.md](docs/install.md)。

## 插件开发

完整契约、生命周期、缓存语义和排错方式见 **[docs/plugins.md](docs/plugins.md)**。

- 示例插件：[sdk/sample/Watt.Plugin.Sample/](sdk/sample/Watt.Plugin.Sample/)（返回一台虚拟的 42% 键盘，并在它下面添加五种面板组件，用于验证加载链路和组件收发）；
- 插件开发资料：[sdk/README.md](sdk/README.md)、[sdk/AI-PROMPT.md](sdk/AI-PROMPT.md)、[sdk/capture-template.md](sdk/capture-template.md)、[sdk/ACCEPTANCE.md](sdk/ACCEPTANCE.md)；
- 契约源码：`src/Watt.Plugin.Contracts/`；HID/WinRT 辅助：`src/Watt.Plugin.Support/`。

最少步骤：

1. 用 `Watt.exe --diagnose report.txt` 确认设备需要新插件，并采集 VID/PID、usage、报文和电量字段；
2. 参考 `sdk/sample/Watt.Plugin.Sample/` 新建 net48 类库，实现 `IBatteryPlugin`（通常继承 `BatteryPluginBase`）；
3. `dotnet build <工程>.csproj -c Release`；
4. 把 DLL 复制到 `%LOCALAPPDATA%\Watt\plugins`，重启 Watt；
5. 用 `--plugins`、`--selftest`、`--diagnose` 验证。

注意：插件以进程内完全信任代码运行，只安装可信来源的 DLL；不要引用 NuGet 外部包；不要自己维护缓存/删除逻辑。

## 开发与调试

编译出的 `Watt.exe` 内置若干诊断模式（不影响正常使用）：

| 参数 | 作用 |
| --- | --- |
| `--selftest <file.json>` | 加载插件、扫描一次外设并输出 JSON 后退出，用于排查「为什么没显示某设备」 |
| `--plugins <file.txt>` | 列出插件搜索目录、已加载插件、元数据与加载错误 |
| `--diagnose <file.txt>` | 输出本机蓝牙/2.4G/HID/电量节点/各插件执行结果的诊断报告 |
| `--plugin-dir <dir>` | 额外插件目录（可重复，或以 `;` 分隔），供开发/测试加载第三方插件 |
| `--snapshot <dir>` | 离屏渲染悬浮窗各种状态为 PNG（设计迭代用），无需显示器 |
| `--panel [--dark] [--empty] [--panel-seconds N]` | 直接预览悬浮窗 |
| `--demo [--close-after N]` | 托盘 + 悬浮窗使用假数据运行，便于截图 |
| `--close-after N` | 正常托盘模式运行 N 秒后自动退出（自动化测试用） |

运行日志写在 exe 同目录的 `watt-startup.log`（超过 1 MB 轮换为 `.1`）。诊断参数缺少值、输出文件无法写入时会以非零退出码结束（`2` = 参数错误，`1` = 运行/写入失败），方便自动化判断。

### 自动化测试

仓库自带一套不依赖第三方测试框架的 net48 测试工程，覆盖电量调度/合并/缓存、插件加载与覆盖、设备偏好、BLE 计数保护、自启逻辑、面板 UI 与诊断模式：

```cmd
tests\run-tests.cmd
```

测试会把 `WATT_DATA_DIR` 指向 `.test-out\test-data\`，不会读写 `%LOCALAPPDATA%\Watt` 的真实缓存；UI 测试在 STA 线程创建控件但不会显示窗口。也可以给测试传过滤词，例如 `tests\run-tests.cmd battery`。

开发/自动化时可以用 `WATT_DATA_DIR` 环境变量把整个数据目录（`last-known.json`、`devices.json`、`ble-battery-guard.txt`、`plugins\`、`plugin-data\`）重定向到临时目录：

```cmd
set "WATT_DATA_DIR=%TEMP%\watt-test-data"
Watt.exe --selftest "%TEMP%\selftest.json"
```

## 目录结构

```
watt/
├─ src/
│  ├─ Watt/                     # net48 WPF 托盘程序（宿主）
│  │  ├─ App.xaml(.cs)          # 生命周期、单实例、托盘/悬浮窗/插件加载
│  │  ├─ Battery/               # BatteryService 调度、合并、LastKnownStore
│  │  ├─ Plugins/               # PluginHost：发现/加载内置与第三方插件
│  │  ├─ Services/              # 自启、单实例、主题监听
│  │  ├─ Tray/                  # 托盘图标、右键菜单、一级托盘固定
│  │  ├─ UI/                    # 悬浮窗、面板、主题、图标字形
│  │  └─ Diagnostics/           # --snapshot / --diagnose
│  ├─ Watt.Setup/               # C# 安装/卸载程序
│  ├─ Watt.Plugin.Contracts/    # 公共插件 SDK（模型 + IBatteryPlugin 接口）
│  ├─ Watt.Plugin.Support/      # 插件复用库（HID、WinRT、设备分类、HFP 读取）
│  ├─ Watt.Plugins.Windows/     # 内置插件：Windows AEP + HFP 节点
│  └─ Watt.Plugins.BleGatt/     # 内置插件：BLE GATT 0x180F/0x2A19
├─ tests/                        # 自动化测试工程与 test-only 插件
│  ├─ Watt.Tests/                # 无第三方框架的 net48 测试运行器
│  └─ plugins/                   # 同 Id 覆盖测试用的小插件
├─ sdk/                         # 插件开发资料：提示词、采集模板、验收清单、示例
│  └─ sample/Watt.Plugin.Sample/ # 可构建的示例第三方插件
├─ tools/IconGen/               # 托盘/应用图标生成器（矢量 → 多尺寸 ICO）
├─ assets/                      # 托盘/应用图标与设计预览
├─ docs/                        # 安装、插件契约、设备支持、图标说明
├─ build.cmd                    # 构建并生成 dist\Watt-<version>-win-x64
├─ README.md
└─ .gitignore
```

`dist/` 是 `build.cmd` 生成的发行版目录/zip，不在仓库中提交；安装和卸载入口只出现在发行版目录里。

## 已知限制

- 只显示被插件观察到、且能读到电量（或已有缓存）的设备；从未上报过电量的设备不会出现。
- Windows AEP 的电量可能由 Windows 自己缓存，休眠时显示的是最后一次值；蓝牙经典耳机能否显示取决于 Windows 或耳机固件是否上报（本机实测 EDIFIER Fit900NB 走 HFP 节点读取）。
- 厂商私有协议（2.4G dongle、厂商 HID 协议、厂商查询帧等）默认不内置；需要时通过插件扩展，见 [插件开发文档](docs/plugins.md) 与 [支持设备与数据来源](docs/supported-devices.md)。
- 本项目的构建、UI、托盘、自启与安装脚本已在 Windows 11 上验证；本机已实测标准蓝牙耳机 EDIFIER Fit900NB 的 HFP 节点电量，其他型号仍需实机确认。
- 程序无网络访问、无遥测；只读取本机蓝牙/HID 设备 API、写入自启注册表项、日志和本地缓存。
- 托盘图标置顶依赖 Windows 11 的通知区域设置（`HKCU\Control Panel\NotifyIconSettings` 的 `IsPromoted`）。正常启动/升级会重试并重新注册图标；如果升级后 Explorer 完全没有为 Watt 生成设置项，Watt 会在约 15 秒后自动重启一次 Explorer 来恢复一级托盘图标（只在缺失条目时触发，正常情况下不会重启）。如果系统策略或第三方任务栏工具拦截，可能仍需重新登录后生效。
- 悬浮窗固定出现在主显示器（任务栏所在屏幕）的右下角；多显示器下不会跟随副屏任务栏。
- 插件是进程内完全信任代码，没有沙箱；当前没有热加载/卸载机制。

## 技术说明

- 目标框架 .NET Framework 4.8（Windows 11 自带），WPF + WinForms（仅用于 `NotifyIcon`），x64；主程序约 260 KB，另有插件 SDK DLL 与内置插件。
- **插件架构**：`PluginHost` 从 `<安装目录>\plugins`、`%LOCALAPPDATA%\Watt\plugins` 和 `--plugin-dir` 加载 DLL；每个插件实现 `IBatteryPlugin.ReadAsync`，返回“观察到的设备 + 是否在线”，不直接写缓存。宿主负责并行调度、超时、按 Priority 合并去重、LastKnownStore 持久化，以及连续 3 次 `HardwarePresent=false` 后清理该插件的缓存设备。完整契约见 [docs/plugins.md](docs/plugins.md)。
- **自动刷新**：`BatteryService` 每 60 秒扫描一次；已连接的 BLE 设备会直接读取 uncached GATT，并以 Priority 5 覆盖 Windows AEP 缓存（Priority 10），避免系统缓存值掩盖新电量。Windows AEP / 经典 HFP 是否更新取决于系统和设备；休眠设备按设计保留缓存，可用面板右上角的刷新按钮强制重扫。
- WinRT 蓝牙 API 通过本地 `Windows.winmd` 直接引用；`WinRtAsync` 适配器把 `IAsyncOperation<T>` 转成 `Task<T>`，放在 `Watt.Plugin.Support` 供插件复用。
- 经典蓝牙 HFP 节点电量通过 SetupAPI 读取 `DEVPKEY_Device_BatteryLevel`；第三方插件可以使用 `Watt.Plugin.Support` 中的 HID 封装实现自己的协议。
- 图标：面板使用系统 `Segoe Fluent Icons`（与 Windows 11 设置页同源）；托盘图标由 `tools/IconGen` 矢量绘制并逐尺寸渲染，保证 16 px 下仍是清晰的黑色线稿。
- 单实例：命名互斥体 `Local\Watt.SingleInstance` + 激活事件；重复启动只会唤出已有实例的悬浮窗。
- 插件以进程内完全信任代码运行；只安装可信来源的插件 DLL。
- 设备支持与数据来源（含 HFP 方法来源署名）：[docs/supported-devices.md](docs/supported-devices.md)。
