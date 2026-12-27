# FluentUSB

一个常驻托盘的 U 盘小工具。插上 U 盘时弹张卡片告诉你插了什么，要翻文件的时候再打开内建的文件浏览器，复制、移动、弹出都在里面完成。界面按 Windows 11 的样子做，深浅色跟着系统走。

> 提示：这个项目是靠氛围编程写出来的（包括此README.md，除了这句话）。如果你对这类项目有天然的排斥，敬请无视此项目，谢谢。

## 能做什么

### 插上就有反应

- 后台监听设备插拔，插上 U 盘直接弹提示卡片：卷标、盘符、文件系统、容量用了多少，点一下就能进去
- 移动固态、硬盘盒这类不以「可移动磁盘」身份出现的设备也能认出来
- 主窗口列出当前插着的 U 盘，拔掉自动消失；没有设备时是一块空状态
- 在外面格式化了或者改了卷标，界面会自己跟上，不用拔下来重插
- 托盘里会多一个 U 盘图标，点开是设备卡片，「打开」和「弹出」并排放着
- 弹出走系统那套安全删除，成功后列表项和文件窗口一起收掉，系统托盘的残留图标也不会留下

### 内建文件浏览器

- 双击 U 盘直接进内建浏览器，不再跳到资源管理器
- 点表头排序，拖列宽，按名称 / 时间 / 类型 / 大小分组，分组能折起来
- 大目录按可视区域逐行加载，后台读盘，切目录不会卡住界面
- 新建文件夹、剪切、复制、粘贴、重命名、删除、显示隐藏文件、看属性，常用的都在顶部命令栏和右键菜单里
- 右键「属性」调的是系统那个属性对话框，不是自己画的山寨版
- 勾选按路径记录，切目录、排序、刷新都不会丢；删除走回收站，删之前会在窗口里问一句
- 剪贴板和系统资源管理器双向通用，可以在两边互相复制粘贴
- 批量复制：系统位置那边「复制到 U 盘」，U 盘这边「复制到桌面」「复制到其他位置…」，同名文件自动改名
- 从资源管理器直接把文件拖进窗口就能复制，按住 Shift 是移动；顶部会展开一条投放区，指针旁边也会提示落到哪个文件夹
- 鼠标和触屏默认双击打开（单击仅选中）；可在设置「通用 → 文件」中开启「单击进入文件夹」；长按弹菜单、长按拖出文件，滑动不会误触发

### 设置与外观

- 设置窗口分「外观 / 通用 / 更新 / 关于」四页，导航条会滑动，切页有淡入
- 背景效果有 Mica、Mica Alt、亚克力 11、半透明、纯色，系统不支持的直接置灰并说明原因，不会选了没反应
- 背景不透明度可调，深浅色跟随系统
- 插入弹窗的外观和主界面分开设置：卡片式（自绘阴影）或整窗式（系统材质），弹窗背景、不透明度、停靠在哪一角、显示多久都能单独调
- 多个弹窗会自己排队堆叠，鼠标放上去倒计时暂停
- 开机自启、启动时显示主窗口、首次启动的引导页，都能在通用页里改；引导也可以重新跑一遍
- 翻页笔提示：可在通用页开启，插入翻页笔（新增的键盘类 HID 设备）时弹窗，可一键打开 PowerPoint；首次开启会先录入当前设备基线，误报设备可标记为普通键盘或不再提示
- 悬浮窗层级：提示弹窗（U 盘 / 更新 / 翻页笔）可选普通窗口、普通置顶或 UIA 置顶，并可设置置顶保持方式；UIA 置顶首次使用会弹出引导，确认后以管理员身份准备一份位于 `Program Files` 的签名副本（Windows 要求），之后普通权限启动即可；没有令牌时自动回退为普通置顶
- 关于页能看到版本、设置文件和日志目录，点了直接打开文件夹

### 自动更新

- 更新页会读 GitHub Releases，分正式版、Beta、Nightly 三个频道，选 Beta 或 Nightly 会提醒风险
- 默认启动 3 秒后静默检查一次，有新版才弹窗，点一下进更新页
- 下载走多段并行，完成后校验大小和 SHA-256，然后自己替换 exe；装在 Program Files 这种没权限的目录会弹 UAC，取消授权不会改动文件，替换失败也会把旧版本放回原位
- 装完点「重启并应用」，更新后的版本会先保留旧版备份，正常完成启动后才清掉旧文件和下载缓存；如果新版本在启动阶段崩溃，下次启动会自动恢复 `.old` 回滚到旧版本并提示（如果新 exe 本身完全无法运行，需要手动把 `.old` 改回原名）
- 还有两个小彩蛋，等你自己碰到

## 下载哪个

每个架构有两个包，按需选一个就行：

| 文件 | 架构 | 说明 |
| --- | --- | --- |
| `FluentUSB-<tag>-win-x64.exe` | x64 | 自包含，双击就能跑，不用装 .NET |
| `FluentUSB-<tag>-win-x86.exe` | x86 | 同上，给 32 位系统用 |
| `FluentUSB-<tag>-win-arm64.exe` | ARM64 | 同上，给 Windows on ARM 用 |
| `FluentUSB-<tag>-x64-framework-dependent.exe` | x64 | 框架依赖，体积小，需要先装 .NET 11 桌面运行时 |
| `FluentUSB-<tag>-x86-framework-dependent.exe` | x86 | 同上 |
| `FluentUSB-<tag>-arm64-framework-dependent.exe` | ARM64 | 同上 |

`<tag>` 以 [Releases](https://github.com/MichaelRT-5012/FluentUSB/releases) 页面最新 tag 为准（例如正式版 `v1.0.0`），具体文件名请对照对应 Release 的资产列表。拿不准就下第一个。程序内的自动更新只会拉自包含版本，框架依赖包留给手动下载。

目前没有代码签名，SmartScreen 可能会拦一下，点「更多信息 → 仍要运行」即可。

## 技术栈

- [Avalonia UI](https://avaloniaui.net/) 12.2.1 + Fluent 主题
- MVVM：CommunityToolkit.Mvvm
- .NET 11，只支持 Windows
- 内置 HarmonyOS Sans SC 字体（Regular / Medium）

## 目录结构

```
FluentUSB/
├── Controls/        # 入场动画、下拉浮层动画、数值滑块
├── Models/          # 设置、U 盘信息、更新数据
├── Services/        # 设备监听、盘符探测、背景材质、设置存储、更新与部署
├── ViewModels/      # 主窗口、设置、更新、文件浏览器
├── Views/           # 窗口与弹窗（AXAML）
├── Assets/          # 图标、字体与字体许可
├── Program.cs       # 单实例入口
└── App.axaml(.cs)   # 应用资源、托盘、窗口生命周期
```

## 本地构建

需要 .NET 11 SDK（根目录的 `global.json` 已锁版本）。

```powershell
dotnet build
dotnet run --project FluentUSB.csproj
```

调试参数：`--show` 打开主窗口，`--settings` 打开设置，`--relaunch <pid>` 给「重新启动」用。

## 打包

```powershell
# 自包含单文件（发布用）
dotnet publish FluentUSB.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none `
  -o dist/win-x64

# 框架依赖单文件（需目标机安装 .NET 11 桌面运行时）
dotnet publish FluentUSB.csproj -c Release -r win-x64 --self-contained false `
  -p:PublishSingleFile=true -p:DebugType=none `
  -o dist/fd-win-x64
```

三个架构（`win-x64` / `win-x86` / `win-arm64`）都要出，文件名按 `FluentUSB-<tag>-<rid>.exe` 约定，详细规则见 [AGENTS.md](AGENTS.md) 第 7 节。

## 数据放在哪

- 设置：`%AppData%\FluentUSB\settings.json`
- 日志：`%AppData%\FluentUSB\logs\fluentusb-yyyyMMdd.log`（自动保留最近 14 天）
- 更新缓存：`%LocalAppData%\FluentUSB\updates\`
- 更新待确认标记：`%LocalAppData%\FluentUSB\update-pending.json`（更新正常启动确认后自动删除）

## 已知限制

- 只做 Windows 10 / 11，没有跨平台计划
- 不扫描病毒，不做自动备份，也不整理桌面文件
- 没有代码签名，首次运行可能被 SmartScreen 或杀软报一下
- Windows 10 上 Mica 和亚克力 11 不可用，会显示为禁用并注明原因

## 致谢

- [Avalonia UI](https://avaloniaui.net/)：跨平台 XAML 框架
- [ClassIsland](https://github.com/ClassIsland/ClassIsland)：设置页与动效参考了不少
- HarmonyOS Sans SC：字体版权归华为所有，许可文件随应用一起分发，见 `Assets/Fonts/LICENSE`
