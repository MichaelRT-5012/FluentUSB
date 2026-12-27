# FluentUSB 项目交接说明

> 更新日期：2026-12-27　维护者交接文档，面向下一位接手的人 / Agent。当前提交以 `git log -1` 为准。

---

## 1. 项目目标

FluentUSB 是一个**常驻托盘的 U 盘助手**，只做 Windows 桌面端，核心链路如下：

1. 后台监听 U 盘插拔（不轮询、不卡界面）；
2. 插入后自动弹出提示卡片，点击进入内建文件浏览器（可配置自动播放直接打开）；
3. 主窗口展示当前已连接的 U 盘，支持打开系统位置与安全弹出；
4. 内建文件浏览器支持排序/分组/常用文件操作、与资源管理器互通的剪贴板和拖放、批量复制；
5. 托盘菜单 + 主窗口齿轮都能进入设置，托盘 U 盘图标提供自绘设备浮层（打开 / 弹出）；
6. 支持开机自启、首次启动 OOBE 引导、安全弹出后发送系统原生 Toast；
7. 所有外观设置（背景材质、不透明度、主题、弹窗样式）即时生效并持久化；
8. 插入翻页笔时弹出提示（可按设备基线 / 忽略名单过滤），提示弹窗可配置窗口层级（普通 / 置顶 / UIA 置顶）与置顶保持方式。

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
| 日志 | `%AppData%\FluentUSB\logs\fluentusb-yyyyMMdd.log`（自动保留最近 14 天） |

```
Program.cs                 单实例互斥，创建 Avalonia App
App.axaml(.cs)             应用资源/全局样式；托盘、窗口生命周期、U 盘事件分发
Controls/
  IntroAnimation.cs        设置页/主窗口的错峰上滑入场动画（附加属性）
  ComboPopupMotion.cs      ComboBox 下拉浮层动画（逐帧透明度+缩放）
  AmbientGlow.cs           窗口底层环境光（径向柔光；华丽档极慢平移与呼吸缩放）
  ValueSlider.axaml       带数值显示的滑块
Models/
  AppSettings.cs           可持久化设置（外观、弹窗、启动、托盘、更新等）
  UsbDriveInfo.cs          U 盘信息记录
  FileEntry.cs             文件浏览器展示行与分组模型
  UpdateInfo.cs            更新频道、Release/资产/检查结果、当前构建信息
  PresenterDeviceInfo.cs   翻页笔 / 键盘类 HID 设备信息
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
  PresenterDetectionService.cs HID 到达去抖、翻页笔识别与基线/忽略过滤
  PresenterDeviceProbe.cs  读取 HID 产品信息与按键能力表识别键盘类设备
  PresenterDeviceCatalog.cs 枚举当前键盘类设备、录入/比较基线
  ToastZOrderKeeper.cs     提示弹窗层级（普通/置顶/UIA）与置顶保持
  UiaAccessService.cs      便携版 UIA 置顶一次性准备（Program Files 副本 + 清单 + 自签证书）
  ShellThumbnailService.cs Windows Shell 缩略图提取（STA 后台线程、队列、缓存）
  VisualEffectsService.cs  视觉效果档位解析、系统/远程/触屏检测与窗口效果接入
ViewModels/
  MainWindowViewModel.cs   已连接 U 盘列表、空状态、状态文案、示例盘入口
  FileExplorerViewModel.cs 文件浏览、选择、排序/分组、剪贴板、复制移动与拖放
  SettingsViewModel.cs     外观/弹窗/通用设置、背景展开状态、重置
  OobeViewModel.cs         初次启动引导（五步向导）
  UpdateViewModel.cs       更新页状态、频道选项、下载安装与版本彩蛋
  UsbDriveViewModel.cs     单个 U 盘的展示数据
  FileConflictItem.cs      重名冲突项与处理方式（替换/跳过/并存）
  FileExplorerViewModel.Transfer.cs 复制/移动计划、重名比对与冲突执行
  PresenterDeviceItemViewModel.cs 设置页/基线窗中的键盘类设备行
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
  PresenterToastWindow.axaml 翻页笔插入提示弹窗
  PresenterBaselineWindow.axaml 录入设备基线窗口
  UiaGuideWindow.axaml     启用 UIA 置顶的说明/确认窗
app.uia.manifest          仅在 -p:EnableUIAccess=true 时替换 app.manifest 的 uiAccess 清单
Assets/Fonts/              HarmonyOS Sans SC + LICENSE（许可证要求随应用分发）
```

### 关键机制

- **单实例**：`Program.cs` 用命名互斥；第二个实例通过命名管道（`InstanceBridge`）通知已有实例，由它弹出「已在运行」窗口（重新启动 / 显示主窗口 / 打开设置 / 取消），随后自身退出，任何情况下都只有一个实例。
- **重启**：新进程带 `--relaunch <pid>`，先等旧进程退出再接管互斥体，避免出现短暂双开。
- **窗口生命周期**：`ShutdownMode = OnExplicitShutdown`；关闭主窗口/设置窗只是隐藏或销毁，只有托盘「退出」才结束进程。
- **启动参数**：`--show` 打开主窗口，`--settings` 打开设置窗口，`--oobe` 打开初次引导，`--demo` 注入示例 U 盘，`--relaunch <pid>` 内部用于重启，`--uia` 表示当前已是 Program Files 里的 UIA 副本（避免再次转启，排障/自动化用）。
- **U 盘识别**：除 `DriveType.Removable` 外，还通过存储总线类型识别 USB 固态/硬盘盒（历史坑：只看 Removable 会漏设备）。
- **插拔监听**：独立 STA 线程 + 隐藏顶层窗口接收 `WM_DEVICECHANGE`；插入后在后台轮询等待挂载完成，再回到 UI 线程发事件。
- **背景材质**：`BackdropService` 启动时探测系统能力（Solid / Transparent / Blur / Acrylic10 / Acrylic11 / Mica / Mica Alt），不支持的选项在设置页自动禁用并显示原因；常规窗口通过 `App.AppearanceWindows()` 统一刷新，`UsbTrayWindow` 直接使用主题资源。
- **弹窗**：`UsbToastWindow` 支持「卡片式」与「整窗式」两种绘制方式；整窗式窗口 344×92、卡片式 360×108（可见卡片同为 344×92）；独立配置弹窗背景、浓度、停靠角落与停留时长（默认右下角 8 秒，可调 2–30 秒）；多个弹窗用 `SetSlot` 从贴边槽位插入式堆叠，悬停暂停倒计时；入场从左侧滑入，倒计时为 20fps 缩放填充条，并尊重 Windows「显示动画」开关；自动播放成功时切换为「已自动打开」状态并使用独立时长。`UsbToastWindow`、`UpdateToastWindow`、`PresenterToastWindow` 都通过 `ToastZOrderKeeper` 应用「悬浮窗层级」（普通 / 普通置顶 / UIA 置顶）与「置顶保持」策略（见 8.3）。
- **翻页笔提示**：默认关闭；首次开启且基线为空时会先弹「录入设备基线」窗口。`UsbDeviceMonitor` 额外注册 HID 设备接口通知，`PresenterDetectionService` 按物理设备（ContainerID）合并复合接口并 700ms 去抖后交给 `PresenterDeviceProbe` 探测；当前只要新增 HID 带键盘集合就视为翻页笔（误报可在弹窗点「这是普通键盘」按型号指纹忽略，或「不再提示此设备」按 ContainerID 加入基线）。`PresenterToastWindow` 与 U 盘弹窗共用绘制方式/背景/浓度/主题/停靠位置，独立停留时长（默认 8 秒，2–30 秒），悬停暂停倒计时；主按钮「打开 PowerPoint」（打开最近使用的演示文稿，没有则启动 `powerpnt.exe`），「更多」里含查看设备信息 / 这是普通键盘 / 不再提示此设备。详见 8.2。
- **重名文件冲突**：文件浏览器粘贴、拖入（复制/移动）执行前会递归比对目标位置：目标不存在直接传输；两边都是文件夹则合并（不算冲突项，目标独有的文件保留）；其余同名情况记为冲突项。有冲突时先收起进度浮层，显示应用内模态浮层（标题按文件/文件夹/项目计数），提供「全部替换 / 全部跳过 / 全部并存」与逐项单选（替换 / 跳过 / 并存，默认并存），可勾选「对剩余项都这样」把当前选择同步到后面的项；回车确定、Esc 取消，关闭文件窗口会取消挂起的冲突等待。替换会先删除目标（文件夹递归、清只读），跳过不计入进度总量，并存自动改名为 `name (2)` 这类唯一名称。详见 8.1。
- **提示弹窗层级与 UIA 置顶**：`ToastWindowLevel` 可选普通窗口层级 / 普通置顶 / UIA 置顶；`TopmostRefreshMode` 控制置顶保持（窗口层级变化时（默认，WinEvent `EVENT_OBJECT_REORDER` + 80ms 合并）/ 前台窗口变化时 / 每 200ms / 每 50ms / 关闭），普通窗口层级下该选项禁用。UIA 置顶需要进程持有 UIAccess 令牌：首次选择时弹 `UiaGuideWindow`，确认后以管理员身份执行一次 PowerShell 准备脚本（复制到 `Program Files\FluentUSB`、用 `UpdateResource` 写入 `uiAccess` 清单、创建并信任本机自签证书 `CN=FluentUSB UIA`、签名副本），随后以普通权限重启到已安装副本；之后启动若设置仍是 UIA 置顶且副本存在且不比便携版旧，`Program.Main` 会自动转启副本。没有令牌时回退为普通置顶并在日志记录一次；设置页会显示当前令牌状态与「重新准备」按钮。详见 8.3。
- **内建文件浏览器**：双击 U 盘或点击主窗口/托盘进入；支持按列排序、拖列宽、按名称/时间/类型/大小分组折叠、虚拟化加载、新建/重命名/删除（回收站）/粘贴、与资源管理器互通的剪贴板和拖放、批量复制到桌面/系统位置/U 盘；示例盘（`--demo` 或主窗口连点 5 次）用于调试。文件行高 44px，左侧 28×28 区域显示缩略图（`FileEntry.Thumbnail`），提取失败/文件夹/示例盘回退 Fluent 图标；缩略图由 `ShellThumbnailService`（`IShellItemImageFactory` + `SIIGBF_THUMBNAILONLY`，64px 提取，不带 `BIGGERSIZEOK`）在独立 STA 线程提取（带 Win32 消息泵、`THREAD_MODE_BACKGROUND_BEGIN` 后台优先级），只为虚拟化实际生成的行请求；行容器通过 `AttachedToVisualTree`/`DataContextChanged`/`DetachedFromVisualTree` 做引用计数，滚出视野或复用给其它文件时取消请求，快速滚动不会堆积旧请求；只缓存成功结果（上限 512，淘汰不 Dispose），失败时 `ThumbnailRequested` 复位并按 600ms/1200ms 自动重试（最多 3 次尝试），位图在 UI 线程创建；`NonThumbnailExtensions` 中的类型直接保留图标；设置页「通用 → 文件 → 显示文件缩略图」控制（默认开启，`ShowFileThumbnails`）。
- **安全弹出与托盘浮层**：U 盘托盘图标仅在有设备时出现，点击弹出每台设备一张卡片，底部为「打开 / 弹出」；弹出成功后移除设备节点并发送系统原生 Toast，同时收起对应提示窗与文件窗口。
- **启动与引导**：`StartupService` 管理开机自启；首次启动（无设置文件且无参数）自动弹出 OOBE 五步向导（欢迎 / 启动设置 / 外观与主题 / 悬浮窗层级 / 插入弹窗）；设置「通用」或 `--oobe` 可重新运行引导；可配置启动时是否显示主窗口、主窗口打开位置、插入时是否显示提示、自动播放 U 盘、翻页笔提示、提示弹窗层级与置顶保持、托盘单击行为。
- **设置页**：「背景效果」默认收起，点击标题行展开；行内说明保持一句话；通用页含开机自启、启动行为、主窗口打开位置、自动播放、显示文件缩略图、重新运行引导、翻页笔提示（开关 / 设备基线 / 当前键盘类设备列表）、托盘单击行为、悬浮窗层级（窗口层级 / 置顶保持）；弹窗页含翻页笔提示时长；关于页应用卡片连点 5 次显示构建时间。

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
4. **新增窗口要按需接入外观广播**：使用 `BackdropService` 的窗口需实现 `IAppearanceHost` 并在 `App.AppearanceWindows()` 里返回（`InstanceConflictWindow`、`MessageWindow`、`PresenterToastWindow` 等已接入），否则主题/背景切换不会作用到它；`UsbTrayWindow` 目前直接使用主题资源，未接入该机制。
5. **设置页导航指示条**依赖 `NavLayer` 与按钮的实际位置（`TranslatePoint`），改布局后要重新验证对齐。
6. **字体体积**：两个字重约 15.7 MB；如需发布瘦身可做子集化，但注意保留中文常用字。
7. **参考源码**只用于查阅，已排除编译和版本管理，不要提交进仓库。
8. **UIA 置顶依赖签名与安全路径**：Windows 只给已签名且位于 Program Files 等安全目录的程序发放 UIAccess 令牌；直接用 `-p:EnableUIAccess=true` 构建出的未签名副本放在普通目录会无法启动，调试与普通发布一律使用 `app.manifest`。没有令牌时 UIA 置顶会回退为普通置顶并记一次 Warn 日志。
9. **UIA 副本的更新与时间判断**：UIA 置顶模式下自动更新会重新签名并刷新 Program Files 副本（见 7.5）；`Program.Main` 仅当已安装副本的写入时间不早于当前便携 exe 时才转启它，手动替换便携版后若便携 exe 更新，会在设置里提示并需要点「重新准备」刷新 UIA 副本。运行的是 Program Files 副本时，开机自启注册表会同步指向副本路径。
10. **翻页笔识别会命中所有新增键盘类 HID**：当前判定条件是「带键盘集合的新增 HID 即视为翻页笔」，误报通过弹窗「这是普通键盘」（按型号指纹忽略）或「不再提示此设备」（按 ContainerID 入基线）纠正；HID 设备通知注册失败只会让翻页笔识别不可用，不影响 U 盘监听。
11. **冲突浮层必须能被取消**：`PromptConflictsAsync` 会一直等待用户选择；文件窗口关闭时调用 `CancelConflictPrompt()` 释放等待，新增关闭路径时不要漏掉，否则后台传输任务会一直挂着。
12. **文件传输统一走计划流程**：新增粘贴/拖入入口时统一走 `BuildTransferPlan` →（有冲突则 `PromptConflictsAsync`）→ `ExecuteTransferPlan`（均在 `FileExplorerViewModel.Transfer.cs`），不要绕过冲突比对直接复制/移动。
13. **缩略图只为实际生成的行加载**：在文件行模板的 `DataContextChanged`/`AttachedToVisualTree` 里调用 `RequestThumbnail`，不要遍历目录预加载全部文件；行容器离开视野或复用到其它文件时经引用计数调用 `CancelThumbnail`，避免队列被旧请求塞满；每个文件浏览器窗口持有独立的 `ShellThumbnailService` 实例（避免多窗口互相 `CancelPending`），窗口关闭时 `Dispose`；Shell 提取线程是 STA 且需要泵消息，结果在 UI 线程创建位图并回调，失败不缓存、由 VM 自动重试有限次数，仍失败则静默回退图标。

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
- 翻页笔：设置 → 通用 → 开启「插入翻页笔时提示」会先录入基线；插拔翻页笔（或任意键盘类 HID）观察提示窗与日志中的 `HID 诊断：...`。
- 重名冲突：文件浏览器中拖入/粘贴同名文件，确认浮层可选择替换/跳过/并存，取消后不产生改动。
- UIA 置顶：普通权限下选择 UIA 置顶会弹引导窗并触发一次 UAC；准备完成后日志出现「已获得 UIA 令牌」；未准备时回退普通置顶并记 Warn。UIA 置顶模式下安装更新会弹一次 UAC 重新签名副本，重启后日志应仍显示已获得 UIA 令牌。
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
- 分页拉取 Release：每页 `per_page=100`，沿响应头 `Link` 的 `rel="next"` 继续翻页，最多 20 页（2000 条）；next 地址只接受 `https://api.github.com`。正常只有 1 页时仅消耗 1 次 API 请求。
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
- **UIA 置顶模式**：`ToastWindowLevel == UIAccess` 且当前是已安装副本或已安装副本存在时，更新不走普通替换，而是调用 `UiaAccessService.InstallSignedCopy(newExePath)` 提权执行准备脚本：对下载的新 exe 重新写入 `uiAccess` 清单、复用本机自签证书签名后覆盖安装到 `Program Files\FluentUSB\FluentUSB.exe`。若当前运行的是便携版，则先照常更新便携 exe（保持普通未签名版本），再刷新 UIA 副本；重启时 `Program.Main` 会因副本更新而转启它，UIA 令牌保持有效，无需再手动点「重新准备」。
- 更新替换成功后写入待确认标记 `%LocalAppData%\FluentUSB\update-pending.json`（记录目标 exe 与 `.old` 备份路径）：新版本首次启动在 `Program.Main` 开头登记「已尝试启动」，完成托盘/窗口初始化后由 `App` 调用 `ConfirmStartupHealthy()` 才确认健康并删除 `.old` 与 updates 缓存；若上次启动未完成确认，下次启动由 `HandlePendingUpdateAtStartup()` 自动恢复 `.old`（Program Files 中可能弹一次 UAC）并以 `--update-rolled-back` 重启旧版本提示用户；`.failed` 在后续启动清理。若新 exe 本身完全无法进入 `Main`，需手动把 `.old` 改回原名。`CleanupAtStartup()` 仅在不存在待确认标记时删除 `<exe>.old` 与 updates 缓存。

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
6. **Release 正文**会成为更新页的“更新日志摘要”（去掉 HTML 标签/注释、Markdown 图片/链接/标题/列表/任务标记等修饰后截断到 320 字符），请保持简洁、把重要变更写在前面。
7. **草稿 release 不参与检查**；发布前确认已真正 publish。
8. **频率限制**：匿名 GitHub API 每小时 60 次；拉取 Release 会分页（每页 100 条、最多 20 页），每个分页都计一次请求，因此不要靠堆积大量 release 做归档。
9. **安全边界**：目前只做 TLS + GitHub 提供的 SHA-256 + 大小校验，**没有代码签名**；SmartScreen 可能对下载的 exe 报警。若后续加签名，保持文件名约定不变即可。

### 7.7 本地验证建议

- 把 `<Version>` 临时调到高于所有 release 的版本（如 `9.9.9`）且不发布时，检查应触发彩蛋一；切到 Nightly 频道可看到「强制更新」。
- 测正常更新流程：临时把 `<Version>` 调高（如 `0.1.1`），按 7.6 发布一个 release（可先发 beta + pre-release），旧版本检查应显示“发现新版本”。
- 测并行下载：看日志 `更新包已下载：...（N 字节，32 段并行）`；断网/限流时应出现回退单线程的 Warn 日志。
- 测部署：安装后应出现「重启并应用」，重启后版本号变化、`.old` 被清理；目录不可写时验证 UAC 提权与取消授权的提示。
- 桌面参数测试时先 `Stop-Process -Name FluentUSB -Force`，避免旧实例锁 bin 或触发单实例。

---

## 8. 本周新增机制（2026-12-22 ~ 12-24）

### 8.1 重名文件冲突处理（2026-12-22，`54c950e`）

相关文件：

| 文件 | 职责 |
|---|---|
| `ViewModels/FileConflictItem.cs` | `FileConflictChoice`（KeepBoth / Replace / Skip）与冲突行模型（`DisplayPath`、`IsDirectory`、`Choice`、`ChoiceChanged`） |
| `ViewModels/FileExplorerViewModel.Transfer.cs` | 传输计划 `BuildTransferPlan`、冲突比对、冲突浮层状态、执行 `ExecuteTransferPlan` |
| `ViewModels/FileExplorerViewModel.cs` | 粘贴 / 拖入入口统一调用传输流程（约 `RunTransferAsync`） |
| `Views/FileExplorerWindow.axaml(.cs)` | 应用内冲突浮层、回车/Esc 快捷键、窗口关闭取消等待 |

- **触发入口**：粘贴、拖入（复制与移动/剪切共用同一流程）。开始前先检查目标文件夹存在且可写；随后后台构建传输计划；有冲突时 `EndOperation()` 收起进度浮层，`PromptConflictsAsync` 显示浮层，选择完成后重新显示进度浮层并执行。
- **计划规则**：
  - 目标不存在 → 普通节点直接传输；
  - 源与目标都是文件夹 → 合并节点（`IsMerge`，本身不算冲突项）：递归比对子项，目标中独有的文件保持不动；移动时合并完成后尝试删除已空的源文件夹，复制时同步目录修改时间；
  - 其余同名情况（文件↔文件、文件↔文件夹、文件夹↔文件）→ 冲突节点，`DisplayPath` 是相对目标目录的路径（嵌套时带父文件夹名，如 `资料\说明.txt`）。
- **冲突浮层**：标题按冲突项类型显示「有 N 个重名文件 / 重名文件夹 / 重名项目」；顶部快速按钮「全部替换 / 全部跳过 / 全部并存」；逐项列表显示图标 + 路径 + 单选「替换 / 跳过 / 并存」（默认并存）；底部「对剩余项都这样」勾选后，修改某一项会把选择同步到其后所有项；「取消 / 确定」；窗口级 Enter 确定、Esc 取消；窗口关闭时调用 `CancelConflictPrompt()` 释放等待。
- **执行规则**：
  - 替换：先 `DeleteDestination`（文件夹递归删除，只读文件先清只读属性）再传输；
  - 跳过：不传输，且 `ComputeTotals` 不计入总字节/总项目数，进度保持准确；
  - 并存：`UniqueDestination` 自动生成唯一名称（如 `name (2)`）；同一批中两个同名来源时，后到者也会自动改名并存。
  - 移动：只有全部源都移走才清空剪贴板；有跳过或失败时保留剪贴板，方便重新粘贴。

### 8.2 翻页笔插入提示与设备基线（2026-12-24，`2c2fbf0`）

相关文件：

| 文件 | 职责 |
|---|---|
| `Models/PresenterDeviceInfo.cs` | 翻页笔信息（`Fingerprint`、`DisplayName`、`Manufacturer`、VID/PID、`ContainerId`、`UsagesSummary`、`DetailsText`） |
| `Services/UsbDeviceMonitor.cs` | 除卷到达外，额外注册 HID 设备接口（GUID `4d1e55b2-f16f-11cf-88cb-001111000030`），`DBT_DEVICEARRIVAL` 时解析 `dbcc_name` 并抛出 `HidInterfaceArrived` |
| `Services/PresenterDetectionService.cs` | 忽略未开启设置/非 `VID_`+`PID_` 路径；按物理设备合并复合接口、700ms 去抖；基线/忽略过滤与 5 秒重复抑制；在 UI 线程抛出 `PresenterArrived` |
| `Services/PresenterDeviceProbe.cs` | 打开 HID 接口读取产品/厂商字符串与 `HidP_GetCaps`/`HidP_GetButtonCaps`；按 ContainerID 归并接口；输出 `HID 诊断：...` 日志 |
| `Services/PresenterDeviceCatalog.cs` | 枚举当前已连接键盘类设备（读注册表 `DeviceClasses`），`RecordBaseline()` 把当前设备的 ContainerID 记为基线 |
| `Views/PresenterToastWindow.axaml(.cs)` | 翻页笔提示弹窗与快捷操作 |
| `Views/PresenterBaselineWindow.axaml(.cs)` | 录入基线模态窗（1 秒自动刷新列表，确认后保存基线） |
| `ViewModels/PresenterDeviceItemViewModel.cs` | 设置页/基线窗中的设备行（名称、VID/PID、基线/忽略状态、标记按钮文案） |
| `Models/AppSettings.cs` / `Services/SettingsStore.cs` | 新增设置项与清洗规则 |
| `App.axaml.cs` / `SettingsViewModel` / `OobeViewModel` / `SettingsWindow` / `OobeWindow` | 事件接线、设置页与 OOBE 开关、动作处理 |

设置项：

- `PresenterToastEnabled`：默认 `false`；首次开启且 `PresenterBaseline` 为空时，设置页或 OOBE 会先弹 `PresenterBaselineWindow`，取消则开关自动恢复关闭。
- `PresenterToastDurationSeconds`：默认 8 秒，范围 2–30 秒，悬停暂停倒计时。
- `PresenterBaseline`：已存在键盘类设备的 ContainerID 列表；之后只对不在基线里的新增设备提示。设置页可「重新录入基线」。
- `PresenterIgnoreList`：被标记为普通键盘的设备指纹（`VID_xxxx&PID_xxxx|product|manufacturer` 小写），同型号以后都不提示。

识别与判定：

- `PresenterDeviceProbe.Probe` 只要检测到键盘集合（Generic Desktop 0x01 / Keyboard 0x06）就返回设备信息（`isPresenter = hasKeyboardCollection`）；名称关键词与翻页键数量目前只写入诊断日志。
- 显示名优先用 HID 产品字符串，没有则 `USB 键盘设备 (VID_xxxx PID_xxxx)`；`ResolveGroupKey` 优先读注册表 `SYSTEM\CurrentControlSet\Enum\HID\<device>\<instance>` 的 `ContainerID`，读不到退回 HID 设备 ID。
- 基线按 `ContainerId` 匹配，忽略名单按 `Fingerprint` 匹配；同一设备 5 秒内不重复提示。

弹窗行为：

- 同时只保留一个翻页笔提示窗，新提示到达时先 `Dismiss()` 旧窗。
- 外观复用弹窗设置（绘制方式、弹窗背景、浓度、主题、停靠角落/边距），尺寸为卡片式 360×136 / 整窗式 344×120；入场从左侧滑入 520ms + 淡入，倒计时为 20fps 缩放填充条，尊重 Windows「显示动画」开关；退场淡出 240ms。
- 操作：主按钮「打开 PowerPoint」（有最近使用的 `.pptx` 就打开它，否则启动 `powerpnt.exe`）；「更多」菜单含「查看设备信息」（`MessageWindow` 显示 `DetailsText`）、「这是普通键盘」（指纹加入忽略名单，提示已标记）、「不再提示此设备」（ContainerID 加入基线，提示已加入）；右上角关闭按钮。
- 弹窗同样通过 `ToastZOrderKeeper` 应用悬浮窗层级与置顶保持。

设置页与 OOBE：

- 设置 → 通用新增「翻页笔提示」分组：开关、设备基线摘要 + 「重新录入基线」、当前键盘类设备列表（刷新按钮；每项可「标记为键盘 / 取消标记」）。
- 设置 → 弹窗新增「翻页笔提示时长」滑块。
- OOBE 变为五步（欢迎 / 启动设置 / 外观与主题 / 悬浮窗层级 / 插入弹窗），最后一步包含「插入翻页笔时提示」开关，首次开启同样引导录入基线。

### 8.3 提示弹窗层级与 UIA 置顶（2026-12-24，`6dfc884`）

相关文件：

| 文件 | 职责 |
|---|---|
| `Models/AppSettings.cs` | `ToastWindowLevel`（NormalWindow / Topmost / UIAccess）、`TopmostRefreshMode`（OnZOrderChange / OnForegroundChange / Interval200ms / Interval50ms / Off）、`UiaAdminPrompted` |
| `Services/ToastZOrderKeeper.cs` | 为提示弹窗设置层级并保持置顶（WinEvent 钩子 / 定时器 / `SetWindowPos`）；检测进程是否持有 UIAccess 令牌 |
| `Services/UiaAccessService.cs` | 便携版 UIA 副本的一次性准备脚本、已安装副本路径判断、启动副本 |
| `Program.cs` | 启动时按设置自动转启 Program Files 中的 UIA 副本 |
| `App.axaml.cs` | `RestartApplicationElevatedAsync()`；UIA 副本运行时同步开机自启路径 |
| `ViewModels/SettingsViewModel.cs` / `Views/SettingsWindow.axaml(.cs)` | 悬浮窗层级设置、UIA 状态/重新准备按钮、首次选择引导 |
| `ViewModels/OobeViewModel.cs` / `Views/OobeWindow.axaml(.cs)` | OOBE 第四步「悬浮窗层级」与首次选择引导 |
| `Views/UiaGuideWindow.axaml(.cs)` | 说明 UIA 令牌要求并确认以管理员身份准备重启 |
| `app.uia.manifest` | 带 `uiAccess="true"` 的清单，仅在 `-p:EnableUIAccess=true` 时替换 `app.manifest` |

层级与置顶保持（`ToastZOrderKeeper`）：

- `UsbToastWindow`、`UpdateToastWindow`、`PresenterToastWindow` 构造时各创建一个 keeper；监听 `SettingsStore.ZOrderChanged` 即时重应用，窗口关闭时释放。
- `NormalWindow`：不置顶；`Topmost` / `UIAccess`：`window.Topmost = true` 并在打开后 `EnsureTopmost()`（`SetWindowPos(HWND_TOPMOST, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER)`）。
- 置顶保持方式：
  - `OnZOrderChange`（默认）：`SetWinEventHook(EVENT_OBJECT_REORDER)`，忽略自身窗口，80ms 合并短时间多次事件；每次重设后 150ms 内忽略后续事件，避免风暴；
  - `OnForegroundChange`：`EVENT_SYSTEM_FOREGROUND` 钩子，前台窗口变化时在 `DispatcherPriority.Background` 投递 `EnsureTopmost`；
  - `Interval200ms` / `Interval50ms`：`DispatcherTimer` 周期重设；
  - `Off`：只在打开/设置变化时置顶一次。
- UIA 令牌检测：`GetTokenInformation(TokenUIAccess)` 缓存在 `Lazy<bool>`；选择 UIA 置顶但无令牌时仍按普通置顶处理，并只记一次 Warn 日志（设置页状态文案显示「未获得 UIA 令牌（将回退普通置顶）」）。

首次选择 UIA 置顶的流程：

1. 设置页或 OOBE 将层级切到 `UIAccess`，只要当前无令牌就弹 `UiaGuideWindow`；取消则把下拉恢复为原层级。
2. 确认后调用 `App.RestartApplicationElevatedAsync()`：仅当 `PrepareAsync` 成功且成功启动 UIA 副本时才写入 `ToastWindowLevel = UIAccess`、`UiaAdminPrompted = true`、`NotifyZOrder()` 并 `SaveNow()`；取消 UAC 或启动失败保持原设置不变并恢复下拉，下次选择 UIA 置顶会重新进入引导。
3. `UiaAccessService.PrepareAsync()` 以 `runas` 启动隐藏 PowerShell 脚本（`%LocalAppData%\FluentUSB\uia-setup.ps1`，日志 `uia-setup.log`）：
   - 暂存当前 exe（单文件或多文件输出目录）；
   - 用 `BeginUpdateResource` / `UpdateResource` 把清单替换为 `uiAccess="true"`（保留单文件包尾部 overlay 数据）；
   - 创建或复用 `CN=FluentUSB UIA` 代码签名自签证书（`LocalMachine\My`），导入 `LocalMachine\Root` 与 `LocalMachine\TrustedPublisher`；
   - `Set-AuthenticodeSignature` SHA256 签名暂存 exe；
   - 旧副本改名为 `.old` 后把新副本安装到 `Program Files\FluentUSB\FluentUSB.exe`。
4. 准备成功后 `StartInstalledCopy("--relaunch <pid> --uia")` 以普通权限启动副本并关闭当前实例；取消 UAC 或失败时弹「未能完成 UIA 准备」说明，并回退普通置顶。
5. 后续启动：`Program.Main` 在单实例互斥前加载设置，若未带 `--uia`、层级为 `UIAccess`、已安装副本存在、当前不是副本且副本写入时间不早于当前 exe，则直接转启副本并退出；副本比便携版旧时只记 Warn 并继续从便携路径启动。设置页在 UIA 置顶且无令牌时显示「重新准备」按钮（`RetryUiaPreparationAsync`）。
6. 运行的是 Program Files 副本且已开启开机自启时，`App.OnFrameworkInitializationCompleted` 会把开机自启注册表同步指向副本路径。

设置页与 OOBE：

- 设置 → 通用新增「悬浮窗层级」分组：「窗口层级」下拉（普通窗口层级 / 普通置顶 / UIA 置顶）+ UIA 状态文案 + 条件显示的「重新准备」按钮；「置顶保持」下拉（窗口层级变化时（推荐）/ 前台窗口变化时 / 每 200ms / 每 50ms（不推荐）/ 关闭），普通窗口层级下整行禁用。
- OOBE 第四步提供相同的「窗口层级」与「置顶保持」设置。

构建注意：

- 普通调试与发布不要传 `-p:EnableUIAccess=true`；`app.uia.manifest` 仅用于构建带 `uiAccess` 清单的 UIA 版本，且必须签名并放在 Program Files 等安全目录，否则系统会拒绝启动。
- 自动更新在 UIA 置顶模式下会通过 `UiaAccessService.InstallSignedCopy` 自动重新签名并更新 UIA 副本（见 7.5）；带 `uiAccess` 清单的副本只放在 Program Files，便携路径始终保留普通未签名 exe。若 UIA 准备失败（取消 UAC 等），更新页会提示错误，仍可在设置里点「重新准备」恢复。

### 8.4 界面视觉效果档位（2026-12-27）

相关文件：

| 文件 | 职责 |
|---|---|
| `Models/AppSettings.cs` | `VisualEffectsLevel`（Off / Light / Standard / Deluxe）与 `VisualEffects` 设置项（默认 Standard） |
| `Services/SettingsStore.cs` | `VisualEffectsChanged` 事件、`NotifyVisualEffects()` 与枚举清洗 |
| `Services/VisualEffectsService.cs` | 档位解析与自动降级、窗口样式类（`fx-off` / `fx-light` / `fx-standard` / `fx-deluxe` / `fx-hover` / `fx-touch` / `fx-anim` / `fx-no-anim`）、触屏按压反馈、华丽档鼠标跟随高光、开关脉冲 |
| `Controls/AmbientGlow.cs` | 窗口底层环境光：两团径向渐变柔光（标准一层 / 华丽两层），华丽档极缓慢平移并轻微呼吸缩放；无分层色带、无线条与离屏模糊，失焦暂停 |
| `App.axaml` | 主题资源 `FxCardStrokeBrush`（高光描边）与 `FxCardBackgroundBrush`（玻璃卡片底色）；触屏命中区样式 |
| `Controls/IntroAnimation.cs` | 关闭档或系统关闭动画时直接显示；华丽档入场附加 0.985→1 缩放 |
| `ViewModels/SettingsViewModel.cs` / `Views/SettingsWindow.axaml(.cs)` | 设置 → 外观「视觉效果」分组（装饰效果下拉 + 档位说明 + 降级小字）、图标底板、卡片高光/悬停浮起、导航指示条与选中项发光投影、滚动页头分隔线、环境光 |
| `Views/MainWindow.axaml`、`OobeWindow.axaml`、`FileExplorerWindow.axaml`、`UsbToastWindow.axaml`、`UpdateToastWindow.axaml`、`PresenterToastWindow.axaml`、`UsbTrayWindow.axaml`、`InstanceConflictWindow.axaml`、`PresenterBaselineWindow.axaml` | 接入 `VisualEffectsService.Attach(this)`，按窗口类应用卡片高光/浮起/玻璃底/弹窗光晕/环境光斑 |

档位与降级规则：

- 四档：**关闭**（仅基础底色与文字）、**轻量**（高光描边、图标底板、渐变分隔线、选中导航项白色高亮与轻发光投影）、**标准**（悬停浮起+柔影、指示条微光、开关脉冲、轻量动效、一层静态光斑、选中导航项增强发光投影）、**华丽**（常驻卡片轻影、两层漂移光斑、跟随高光、玻璃卡片、弹窗强调色光晕、入场缩放）。
- 生效档位 = 用户档位叠加环境限制：远程桌面会话封顶到轻量；系统「动画效果」关闭时保留静态档位但停用动效；触屏不降档，仅把悬停类效果替换为按压反馈（卡片按下 0.985 缩放、开关脉冲）。
- 设置页「装饰效果」下方显示 `VisualEffectsService.NoteText` 小字说明当前精简了什么（远程桌面 / 系统关闭动画 / 触屏替换悬停）。
- 所有装饰只使用渐变、`BoxShadow` 与纯绘制，不使用大面积 `BlurEffect` / `DropShadowEffect`；跟随高光只作用于指针下的一张卡片并节流到约 30fps，触屏/关闭动画时禁用；环境光为径向渐变柔光，华丽档极慢平移与呼吸缩放（20fps，失焦暂停）。
- 触屏样式：`Window.fx-touch` 下 `ToggleSwitch` 命中区放大到 48×44、`ComboBox` 最小高度 40。
