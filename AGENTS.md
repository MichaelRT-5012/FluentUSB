# FluentUSB 项目交接说明

> 更新日期：2026-12-20　维护者交接文档，面向下一位接手的人 / Agent。当前提交以 `git log -1` 为准。

---

## 1. 项目目标

FluentUSB 是一个**常驻托盘的 U 盘助手**，只做 Windows 桌面端，核心链路如下：

1. 后台监听 U 盘插拔（不轮询、不卡界面）；
2. 插入后自动弹出提示卡片，点击进入内建文件浏览器（可配置自动播放直接打开）；
3. 主窗口展示当前已连接的 U 盘，支持打开系统位置与安全弹出；
4. 内建文件浏览器支持排序/分组/常用文件操作、与资源管理器互通的剪贴板和拖放、批量复制；
5. 托盘菜单 + 主窗口齿轮都能进入设置，托盘 U 盘图标提供自绘设备浮层（打开 / 弹出）；
6. 支持开机自启、首次启动 OOBE 引导、安全弹出后发送系统原生 Toast；
7. 所有外观设置（背景材质、不透明度、主题、弹窗样式）即时生效并持久化。

**视觉目标**：WinUI 3 / Windows 11 的观感，外观语言以 ClassIsland 2.1.0.1 为参照（连体设置卡片、NavigationView 侧栏、DodgerBlue 强调色、错峰入场动画）。

**明确的非目标（目前没做）**：病毒扫描 / 自动备份 / 跨平台 / 本地化。

---

## 2. 技术栈与整体结构

| 项 | 值 |
|---|---|
| 运行时 | .NET 11（`net11.0`），仅 Windows（`SupportedOSPlatform("windows")`） |
| UI | Avalonia 12.2.1 + 内置 FluentTheme（**未使用 FluentAvalonia**） |
| MVVM | CommunityToolkit.Mvvm 8.4.1 |
| 字体 | 内置 HarmonyOS Sans SC（Regular / Medium，约 15.7 MB） |
| 设置文件 | `%AppData%\FluentUSB\settings.json` |
| 日志 | `%AppData%\FluentUSB\logs\fluentusb-yyyyMMdd.log` |

```
Program.cs                 单实例互斥，创建 Avalonia App
App.axaml(.cs)             应用资源/全局样式；托盘、窗口生命周期、U 盘事件分发
Controls/
  IntroAnimation.cs        设置页/主窗口的错峰上滑入场动画（附加属性）
  ComboPopupMotion.cs      ComboBox 下拉浮层动画（逐帧透明度+缩放）
  ValueSlider.axaml       带数值显示的滑块
Models/
  AppSettings.cs           可持久化设置（外观、弹窗、启动、托盘、更新等）
  UsbDriveInfo.cs          U 盘信息记录
  FileEntry.cs             文件浏览器展示行与分组模型
  UpdateInfo.cs            更新频道、Release/资产/检查结果、当前构建信息
Services/
  UsbDeviceMonitor.cs      隐藏窗口 + WM_DEVICECHANGE 监听插拔
  UsbDriveProbe.cs         盘符探测、USB 总线识别、容量信息
  UsbEjectService.cs       锁定卷、卸载卷并移除设备节点（安全弹出）
  BackdropService.cs       材质能力检测 + 窗口背景应用
  BackdropNative.cs        DWM/Mica/Acrylic 的 P/Invoke
  SettingsStore.cs         设置加载/保存/变更事件
  StartupService.cs        开机自启（当前用户 Run 注册表项）
  SystemThemeWatcher.cs    轮询系统任务栏明暗，切换托盘 U 盘图标颜色
  SystemToast.cs           安全弹出后发送系统原生 Toast
  TrayPopupDismisser.cs    点击浮层外部时关闭 U 盘托盘浮层
  DemoDriveCatalog.cs      调试用示例 U 盘（内置虚拟目录）
  FileClipboard.cs         应用内文件剪贴板
  InstanceBridge.cs        命名管道：第二个实例通知已有实例
  UpdateService.cs         GitHub Releases 检查、频道识别、版本比较、资产选择
  UpdateDeploymentService.cs 更新包下载（多段并行）、校验、自替换部署与启动清理
  Log.cs                   文件日志
ViewModels/
  MainWindowViewModel.cs   已连接 U 盘列表、空状态、状态文案、示例盘入口
  FileExplorerViewModel.cs 文件浏览、选择、排序/分组、剪贴板、复制移动与拖放
  SettingsViewModel.cs     外观/弹窗/通用设置、背景展开状态、重置
  OobeViewModel.cs         初次启动引导（四步向导）
  UpdateViewModel.cs       更新页状态、频道选项、下载安装与版本彩蛋
  UsbDriveViewModel.cs     单个 U 盘的展示数据
Views/
  MainWindow.axaml         主窗口（列表 / 空状态 / 系统位置 / 设置入口）
  SettingsWindow.axaml     设置窗口（导航 + 外观 / 通用 / 更新 / 关于）
  FileExplorerWindow.axaml 内建文件浏览器
  UsbToastWindow.axaml     插入提示弹窗（卡片式 / 整窗式 / 自动播放成功态）
  UpdateToastWindow.axaml  启动自动检查到新版本时的提示浮窗
  OobeWindow.axaml         初次启动引导窗口
  UsbTrayWindow.axaml      U 盘托盘图标的自绘浮层（打开 / 弹出）
  MessageWindow.axaml      通用说明弹窗
  InstanceConflictWindow.axaml  重复启动提示窗（重启/显示主窗口/打开设置/取消）
Assets/Fonts/              HarmonyOS Sans SC + LICENSE（许可证要求随应用分发）
```

### 关键机制

- **单实例**：`Program.cs` 用命名互斥；第二个实例通过命名管道（`InstanceBridge`）通知已有实例，由它弹出「已在运行」窗口（重新启动 / 显示主窗口 / 打开设置 / 取消），随后自身退出，任何情况下都只有一个实例。
- **重启**：新进程带 `--relaunch <pid>`，先等旧进程退出再接管互斥体，避免出现短暂双开。
- **窗口生命周期**：`ShutdownMode = OnExplicitShutdown`；关闭主窗口/设置窗只是隐藏或销毁，只有托盘「退出」才结束进程。
- **启动参数**：`--show` 打开主窗口，`--settings` 打开设置窗口，`--oobe` 打开初次引导，`--demo` 注入示例 U 盘，`--relaunch <pid>` 内部用于重启（排障/自动化用）。
- **U 盘识别**：除 `DriveType.Removable` 外，还通过存储总线类型识别 USB 固态/硬盘盒（历史坑：只看 Removable 会漏设备）。
- **插拔监听**：独立 STA 线程 + 隐藏顶层窗口接收 `WM_DEVICECHANGE`；插入后在后台轮询等待挂载完成，再回到 UI 线程发事件。
- **背景材质**：`BackdropService` 启动时探测系统能力（Solid / Transparent / Blur / Acrylic10 / Acrylic11 / Mica / Mica Alt），不支持的选项在设置页自动禁用并显示原因；常规窗口通过 `App.AppearanceWindows()` 统一刷新，`UsbTrayWindow` 与 `MessageWindow` 直接使用主题资源。
- **弹窗**：`UsbToastWindow` 支持「卡片式」与「整窗式」两种绘制方式；整窗式窗口 344×92、卡片式 360×108（可见卡片同为 344×92）；独立配置弹窗背景、浓度、停靠角落与停留时长（默认右下角 8 秒，可调 2–30 秒）；多个弹窗用 `SetSlot` 从贴边槽位插入式堆叠，悬停暂停倒计时；入场从左侧滑入，倒计时为 20fps 缩放填充条，并尊重 Windows「显示动画」开关；自动播放成功时切换为「已自动打开」状态并使用独立时长。
- **内建文件浏览器**：双击 U 盘或点击主窗口/托盘进入；支持按列排序、拖列宽、按名称/时间/类型/大小分组折叠、虚拟化加载、新建/重命名/删除（回收站）/粘贴、与资源管理器互通的剪贴板和拖放、批量复制到桌面/系统位置/U 盘；示例盘（`--demo` 或主窗口连点 5 次）用于调试。
- **安全弹出与托盘浮层**：U 盘托盘图标仅在有设备时出现，点击弹出每台设备一张卡片，底部为「打开 / 弹出」；弹出成功后移除设备节点并发送系统原生 Toast，同时收起对应提示窗与文件窗口。
- **启动与引导**：`StartupService` 管理开机自启；首次启动（无设置文件且无参数）自动弹出 OOBE 四步引导；设置「通用」或 `--oobe` 可重新运行引导；可配置启动时是否显示主窗口、主窗口打开位置、插入时是否显示提示、自动播放 U 盘与托盘单击行为。
- **设置页**：「背景效果」默认收起，点击标题行展开；行内说明保持一句话；通用页含开机自启、启动行为、主窗口打开位置、自动播放、重新运行引导、托盘单击行为；关于页应用卡片连点 5 次显示构建时间。

---

## 3. 本次外观整改（已完成）

参照本地 `ClassIsland-2.1.0.1` 源码逐项对齐，不是凭感觉调色：

### 3.1 设计令牌

| 令牌 | 值 |
|---|---|
| 字体 | HarmonyOS Sans SC（`avares://FluentUSB/Assets/Fonts/#HarmonyOS Sans SC`） |
| 字号 | 页面标题 28 Normal / 副标题 20 SemiBold / 正文 14 / 说明 12 |
| 强调色 | DodgerBlue `#1E90FF`（覆盖 `SystemAccentColor` 及 6 个明暗变体） |
| 卡片 | 4px 圆角、1px `CardStrokeColorDefault` 描边、16 内边距、64 最小高度、20px 图标列 |
| 导航 | 36px 项高、20px 图标列 + 12 间距、4px 圆角、选中 3×16 强调色指示条 |
| 设置容器 | 左右 12/18 内边距、卡片间距 4px（对应 `settings-container`） |
| 入场动画 | 25ms 错峰、0.75s、`SplineEasing(0,1,0,1)`、从 Y=50 上滑淡入 |

> 注意：早期用户曾选择「强调色跟随系统」，后来为了贴近 ClassIsland 改成了固定 DodgerBlue。若要恢复跟随系统，删除 `App.axaml` 两个 ThemeDictionaries 中的 `SystemAccentColor*` 与 `SystemControlBackgroundAccentBrush` 覆盖即可（FluentTheme 会自动取系统强调色）。

### 3.2 具体改动

- **全局**（`App.axaml`）：字体/字号层级、DodgerBlue、Button/ComboBox/RadioButton 的圆角与最小高度、卡片与分组样式。
- **设置窗口**（`Views/SettingsWindow.axaml` + `.cs`）：
  - 1040×660，240px 侧栏（分组标题「个性化 / 应用」），版本号放侧栏底部；
  - 页面标题 28px，内容边距 12/18；
  - 设置行按 SettingsExpander 规格；「背景效果」「弹窗背景」改成**一张卡片内含标题行 + 分隔线 + 多条整行可点选项**的展开式结构；
  - 入场动画 + 分类切换重新播放；导航指示条弹簧滑行。
- **主窗口**（`Views/MainWindow.axaml`）：强调色应用图标、标题/副标题/状态、卡片化 U 盘列表（盘符、容量、安全弹出）、圆角空状态，以及打开系统位置和设置按钮。
- **关于页**：应用信息、运行系统、构建时间（应用卡片连点 5 次显示）、文件位置（设置/日志目录可直接打开）、开源与致谢（含 HarmonyOS Sans 版权与许可声明）。
- **动画**：`Controls/IntroAnimation.cs`（入场）、`ComboPopupMotion`（下拉）、切页淡出；另有 OOBE 分步动画、文件浏览器列表/分组/拖放动画、插入弹窗滑入与托盘浮层淡入。

### 3.3 期间修掉的坑

- Avalonia 12 的 `Button` **默认内容左对齐** → 已在全局样式显式居中（表现为「关闭」按钮文字贴左）。
- Fluent 的 `RadioButton.Padding` **不会移动单选圆点**，只会移动内容（模板中圆点固定占 20px 列）→ 选项行用 `Margin=16` + `Padding=20,10`，让圆点落在图标列、文字与标题列对齐。
- 扩展客户区（`ExtendClientAreaToDecorationsHint`）在 Avalonia 12 下会导致原生标题文字与自绘文字重叠、**窗口无法拖动**（`ExtendClientAreaChromeHints` 已被移除）→ 已回退为原生标题栏，应用标识下沉到侧栏。
- `ClassIsland-master/`、`ClassIsland-2.1.0.1/` 放在仓库内会被 SDK 当源码编译（曾报 2434 个错误）→ `FluentUSB.csproj` 中排除，并加入 `.gitignore`。

### 3.4 2026-11-21 后续调整

- **文字精简**：删除主窗口空状态副文案与底部提示、设置页系统能力说明条、关于页应用描述与「应用信息」分组标题；设置行说明改为短句；删除侧栏「设置」副标题。
- **背景效果默认收起**：标题行改为整行按钮（带旋转箭头），由 `IsBackdropExpanded` 控制展开；「弹窗背景」仍随整窗式显示。
- **关于页**：应用卡片改为可点击按钮卡片（悬停/按下反馈），连点 5 次显示构建时间；设置文件/日志目录各加「打开」按钮。
- **切页动画**：修复切换分类先闪现一帧的问题——新页同步复位子项、旧页 150ms 淡出；`IntroAnimation` 复位前先摘除过渡，避免从终态“倒放”。
- **背景选项对齐**：圆点移到图标列、文字与标题列对齐（16px 圆点列 + 20px 内边距），选中/悬停改为整行高亮。
- **整窗式弹窗**：窗口缩到 344×92，与卡片式可见尺寸一致；切换绘制方式时重新贴边。
- **重复启动**：命名管道通知已有实例，弹出四选项提示窗；「重新启动」用 `--relaunch <pid>` 等待旧进程退出。

---

## 4. 已知问题与开发陷阱

1. **管理员权限会锁 `bin` 目录**：调试一律用普通权限启动，否则构建无法覆盖产物。
2. **动画必须静默降级**：所有 `Transitions` / 控件查找都包 `try/catch`；未注册动画器的属性直接补间会导致 UI 线程崩溃。
3. **入场动画必须先复位再挂过渡**：`IntroAnimation` 复位子项前会把 `Transitions` 置空；切页动画必须同步复位，用 `Dispatcher.Post` 晚一帧会先闪现完整内容。
4. **新增窗口要按需接入外观广播**：使用 `BackdropService` 的窗口需实现 `IAppearanceHost` 并在 `App.AppearanceWindows()` 里返回（`InstanceConflictWindow` 等已接入），否则主题/背景切换不会作用到它；`UsbTrayWindow` 与 `MessageWindow` 目前直接使用主题资源，未接入该机制。
5. **设置页导航指示条**依赖 `NavLayer` 与按钮的实际位置（`TranslatePoint`），改布局后要重新验证对齐。
6. **字体体积**：两个字重约 15.7 MB；如需发布瘦身可做子集化，但注意保留中文常用字。
7. **参考源码**只用于查阅，已排除编译和版本管理，不要提交进仓库。

---

## 5. 接下来建议做什么

### P0（优先）

1. **主窗口容量展示**：`UsbDriveInfo` 已有 `TotalSize/FreeSpace`，`UsbDriveViewModel` 也已有 `UsagePercent/UsageText`（托盘浮层已使用），可在主窗口列表补上容量进度条。
2. **Windows 10 实机验证**：Mica/亚克力 11 应自动禁用并有说明；核对 1024×768、125%/150% 缩放下不裁切（`FitToScreen`）；确认整窗式弹窗在 Win10 无系统圆角时的观感。
3. **回归验证切页动画**：快速来回切换「外观/关于」时，确认不再闪现、旧页不会被延迟任务误隐藏、指示条无残留。

### P1

4. **字体子集化**，减小安装包。
5. **新控件无障碍**：背景效果标题行、关于页应用卡片、目录「打开」按钮的键盘操作与 `AutomationProperties`。

### P2

6. 多屏/高 DPI 下弹窗位置复验；本地化。

---

## 6. 开发与验证

```powershell
# 构建（当前基线：0 警告 0 错误）
dotnet build "d:\FluentUSB\FluentUSB.csproj" -c Debug

# 运行
& "d:\FluentUSB\bin\Debug\net11.0\FluentUSB.exe" --settings
& "d:\FluentUSB\bin\Debug\net11.0\FluentUSB.exe" --show

# 重复启动测试：已有实例会弹出「已在运行」窗口（命名管道通知）
& "d:\FluentUSB\bin\Debug\net11.0\FluentUSB.exe"

# 结束测试实例（避免锁定 bin / 单实例互斥）
Stop-Process -Name FluentUSB -Force
```

- 日志：`%AppData%\FluentUSB\logs\fluentusb-yyyyMMdd.log`
- 设置：`%AppData%\FluentUSB\settings.json`
- 真实设备验证：插入/拔出 U 盘观察弹窗、主窗口列表、托盘菜单。
- SDK 版本：根目录 `global.json` 锁定 .NET 11（`rollForward: latestFeature`），CI 的 `setup-dotnet` 也用 `11.0.x`；升级 SDK 大版本时需同步这三处。

---

## 7. 自动更新机制与发布规范（2026-12-13）

设置页左侧「更新」分类（`SettingsWindow.axaml` + `UpdateViewModel`），顶部是 48px 图标 + 24px 状态标题的主区域，下面是「更新选项」卡片。相关文件：

| 文件 | 职责 |
|---|---|
| `Models/UpdateInfo.cs` | 频道枚举、Release/资产/检查结果、当前构建信息 |
| `Services/UpdateService.cs` | 拉取 GitHub Releases、频道分类、版本比较、按架构选包 |
| `Services/UpdateDeploymentService.cs` | 多段下载、校验、自替换（含 UAC）、启动清理 |
| `ViewModels/UpdateViewModel.cs` | 页面状态、频道/自动检查设置、下载安装命令、两个彩蛋 |
| `Views/UpdateToastWindow.axaml(.cs)` | 启动时发现新版本的提示浮窗 |
| `App.axaml.cs` | 启动 3 秒后按设置静默检查并弹浮窗 |

### 7.1 构建标识与当前频道识别

- 正式版 / Beta 只依赖 `FluentUSB.csproj` 的 `<Version>`（如 `0.2.0`、`0.2.0-beta.1`），程序集 `InformationalVersion` 作为运行时版本来源。
- nightly 由工作流传入 MSBuild 属性，csproj 注入程序集元数据：
  - `-p:BuildChannel=nightly` → `AssemblyMetadata("FluentUSB.Channel", "nightly")`
  - `-p:BuildTag=Nightly-yyyy-MM-dd-HHmm` → `AssemblyMetadata("FluentUSB.BuildTag", ...)`
- `UpdateService.DetectCurrentBuild()` 的判定顺序：先读元数据；没有元数据时，`Version` 带预发布后缀视为 Beta，否则正式版。
- nightly 的“当前版本时间”优先用标签里的时间（按 `Asia/Shanghai` 解析），没有标签时退回当前 exe 的最后写入时间（`InstalledAt`）。
- 版本号解析支持 `v0.2.0`、`0.2.0-beta.1`、`0.2.0-rc.1+sha`；要件为 `major.minor[.patch]`，`+` 后的构建元数据会被忽略。

### 7.2 Release 分类、频道与比较规则

分类（`ParseRelease`）：

1. draft 一律忽略；
2. tag 或 name 以 `Nightly` 开头 → **Nightly**（优先级最高，即使 GitHub 标记为 pre-release）；
3. 其余 `prerelease = true` → **Beta**；
4. 其余 → **稳定版**。

检查频道（设置项 `UpdateChannel`，默认 `Auto`）：

| 设置值 | 实际检查 |
|---|---|
| 自动（Auto） | 跟随当前构建的频道 |
| 正式版 | 只看稳定版 |
| Beta | 稳定版 + Beta（取更新者） |
| Nightly | 只看 Nightly |

比较规则：

- Nightly 之间按标签时间比较（解析失败用 `published_at`），与当前构建则比较 `NightlyTime` / `InstalledAt`。
- 稳定版 / Beta 按语义版本比较；主体版本相同时，正式版 > 预发布版，预发布段逐段比较，完全相同再用发布时间兜底。
- 只请求 `per_page=30`，即最近 30 条 release；更早的版本不参与比较与彩蛋判定。
- 展示版本：稳定版 / Beta 去掉 `v` 前缀，Nightly 显示完整标签。

### 7.3 更新页状态与两个彩蛋

正常状态：尚未检查 → 正在检查（进度条）→ 发现新版本（版本对比、日期、更新日志摘要、下载并安装/发行说明）/ 当前已是最新版本 / 检查失败（网络原因分类提示）。

彩蛋一（“前无古人，后无来者”）：

- 条件：**不区分频道**，GitHub 上没有任何 release 与当前版本号一致。nightly 用注入标签精确匹配，稳定版/Beta 用语义版本（含预发布段）相等匹配。
- 顶部标题「前无古人，后无来者」，副文案说明可能是开发者失误，并提示可强制更新。
- 出现「强制更新」按钮：跳过版本比较，直接下载所选频道的最新 release 并安装；所选频道没有 release 时按钮不显示。

彩蛋二（“只有更新，没有最新”）：

- 条件：程序**自身频道**的最新 release 比当前构建还旧。
- 无可用更新：标题「只有更新，没有最新」，下方绿色文字（`UpdateSuccessBrush`）。
- 与「发现新版本」冲突：标题仍显示「发现新版本」，下方绿色文字追加“您仍可选择更新到最新版本”，下载流程正常。

### 7.4 启动自动检查与提示

- `CheckUpdatesOnStartup`（默认开启）：应用启动 3 秒后静默检查一次，仅当成功且存在更新时弹 `UpdateToastWindow`；失败、已是最新、彩蛋状态都不打扰用户。
- 浮窗点击进入设置「更新」页；倒计时沿用插入弹窗的时长设置（`PopupDurationSeconds`，最少 4 秒），悬停暂停。
- 启动检查使用设置里的频道偏好（Auto 时跟随当前构建频道）。

### 7.5 下载与部署（自替换）

下载（`UpdateDeploymentService.DownloadAsync`）：

- 保存目录：`%LocalAppData%\FluentUSB\updates\<资产名>`，下载中写 `.part`，校验通过才改名。
- 优先多段并行：按约 2MB 一段、限制 **8～32 段**（`CalculateSegments`），每段 HTTP `Range` 独立请求；单片最多重试 3 次，重试时回退该段已计入的进度，避免总进度虚高。
- 任一分段持续失败、服务器返回非 206、或资产未提供大小时，清理分段并回退单线程下载；回退时进度归零重新上报。
- 校验：先比对资产 `size`；GitHub 提供 `digest`（`sha256:...`）时再校验 SHA-256，不匹配直接中止并删除临时文件。
- 进度：`UpdateDownloadProgress` 只带已下载字节/总字节，百分比与实时速度由 VM 计算，界面显示 `已下载 / 总量 · 速度/s`。

安装（`TryApply`）：

- 目录可写：把正在运行的 exe 改名为 `<exe>.old`（Windows 允许重命名运行中的 exe）→ 复制新 exe 到原路径；复制失败自动把 `.old` 改回来。
- 目录不可写（如 Program Files）：写一个临时 PowerShell 脚本，`runas` 提权后执行同样的改名 + 复制，等待进程退出并检查退出码；用户取消 UAC 会提示“已取消管理员授权”。
- 安装完成后状态变为「更新已就绪」，出现「重启并应用」；点击调用 `App.RestartApplication()`，沿用 `--relaunch <pid>` 机制拉起新进程并退出当前实例。
- 下次启动 `Program.Main` 调用 `UpdateDeploymentService.CleanupAtStartup()`：删除 `<exe>.old` 与整个 updates 缓存目录（best-effort，失败只记日志）。

错误提示由 `UpdateService.DescribeError` 分类：DNS 解析失败、无法连接（提示可能需要代理）、超时、API 限流（403/429）、5xx、404、其他 HTTP 状态。

### 7.6 打包与发布规范（必须遵守）

更新页依赖**资产命名与 release 结构**，发布时任何一项不符都会导致无法自动更新：

1. **产物形态**：每个架构一个自包含单文件 exe（与 nightly 一致），必须带内置字体与运行时，用户无需安装 .NET。
   - 可选：额外提供框架依赖单文件 exe，命名 `FluentUSB-<tag>-<arch>-framework-dependent.exe`（`<arch>` 为 x64 / x86 / arm64），目标机需自行安装 .NET 11 桌面运行时。
   - 框架依赖包名刻意不带 `win-`：`FindCurrentAsset` 先按 `-<rid>.exe` 精确匹配、再按名称包含 RID 兜底，这样自动更新永远只会拉自包含包。
   - 打这类包同样要加 `-p:IncludeNativeLibrariesForSelfExtract=true`，否则 SkiaSharp / HarfBuzz / ANGLE 的原生 dll 会散落在 exe 外面。
2. **资产命名**：`FluentUSB-<tag>-<rid>.exe`，其中 `<rid>` 只能是 `win-x64` / `win-x86` / `win-arm64`。
   - 更新端按 `EndsWith("-<当前进程 RID>.exe")` 精确挑选，其次兼容名称中包含 RID 的 exe。
   - 三个架构必须传到**同一个 release**；缺少当前架构资产时页面提示“该版本没有适用于 win-xxx 的安装包”。
3. **Tag / 版本约定**：
   - 正式版：`<Version>` 不带后缀（如 `0.2.0`），tag `v0.2.0`，GitHub release 不勾 pre-release。
   - Beta：`<Version>` 带预发布后缀（如 `0.2.0-beta.1`），tag `v0.2.0-beta.1`，GitHub release 勾选 pre-release。
   - Nightly：标签固定 `Nightly-yyyy-MM-dd-HHmm`（北京时间），由 nightly.yml 生成；同分钟重名会追加短 SHA。nightly 由工作流创建为 pre-release，但分类以 `Nightly` 前缀为准，不受影响。
4. **打包命令**（nightly.yml 已固化，手动发布照抄）：

```powershell
dotnet publish FluentUSB.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none `
  -p:BuildChannel=nightly -p:BuildTag=Nightly-yyyy-MM-dd-HHmm -o out/win-x64
Rename-Item out/win-x64/FluentUSB.exe "FluentUSB-<tag>-win-x64.exe"
```

   - 稳定版 / Beta 不要传 `BuildChannel` / `BuildTag`，版本完全由 `<Version>` 决定。
   - 删除 pdb，只上传 exe。
5. **发布后不要改名或删除资产**：老版本客户端按名称匹配；删除当前版本的 release 会让彩蛋一触发。
6. **Release 正文**会成为更新页的“更新日志摘要”（去掉 Markdown 标题/列表符号，截断到 320 字符），请保持简洁、把重要变更写在前面。
7. **草稿 release 不参与检查**；发布前确认已真正 publish。
8. **频率限制**：匿名 GitHub API 每小时 60 次，只拉最近 30 条 release；不要靠堆积 release 做归档。
9. **安全边界**：目前只做 TLS + GitHub 提供的 SHA-256 + 大小校验，**没有代码签名**；SmartScreen 可能对下载的 exe 报警。若后续加签名，保持文件名约定不变即可。

### 7.7 本地验证建议

- 把 `<Version>` 临时调到高于所有 release 的版本（如 `9.9.9`）且不发布时，检查应触发彩蛋一；切到 Nightly 频道可看到「强制更新」。
- 测正常更新流程：临时把 `<Version>` 调高（如 `0.1.1`），按 7.6 发布一个 release（可先发 beta + pre-release），旧版本检查应显示“发现新版本”。
- 测并行下载：看日志 `更新包已下载：...（N 字节，32 段并行）`；断网/限流时应出现回退单线程的 Warn 日志。
- 测部署：安装后应出现「重启并应用」，重启后版本号变化、`.old` 被清理；目录不可写时验证 UAC 提权与取消授权的提示。
- 桌面参数测试时先 `Stop-Process -Name FluentUSB -Force`，避免旧实例锁 bin 或触发单实例。
