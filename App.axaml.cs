using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Threading;
using FluentUSB.Models;
using FluentUSB.Services;
using FluentUSB.ViewModels;
using FluentUSB.Views;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Versioning;
using System.Threading.Tasks;
using Microsoft.Win32;

// 本应用依赖资源管理器与 Win32 设备消息，仅面向 Windows
[assembly: SupportedOSPlatform("windows")]

namespace FluentUSB;

public partial class App : Application
{
    // 当前存活的插入提示窗，顺序即叠放顺序（均为 UI 线程访问）
    private readonly List<UsbToastWindow> _usbToasts = [];
    private MainWindowViewModel _mainViewModel = new();
    private MainWindow? _mainWindow;
    private SettingsWindow? _settingsWindow;
    private OobeWindow? _oobeWindow;
    private InstanceConflictWindow? _conflictWindow;
    private UpdateToastWindow? _updateToast;
    private UsbDeviceMonitor? _usbMonitor;
    private PresenterDetectionService? _presenterService;
    private PresenterToastWindow? _presenterToast;
    private readonly List<MessageWindow> _messageWindows = [];

    // 每个盘符一个内建文件浏览器，重复打开时只激活已有窗口
    private readonly Dictionary<string, FileExplorerWindow> _explorerWindows = new(StringComparer.OrdinalIgnoreCase);

    // 两个托盘：主程序常驻；U 盘托盘仅在有设备时显示，并使用自绘浮层
    private TrayIcon? _mainTray;
    private TrayIcon? _usbTray;
    private UsbTrayWindow? _usbTrayWindow;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        // 设置必须在创建任何窗口前加载（背景、主题、弹窗行为都依赖它）
        SettingsStore.Load();

        // 运行的是 Program Files 里的 UIA 副本时，同步开机自启指向它，避免以后又从旧便携路径启动
        if (UiaAccessService.IsCurrentInstalledCopy && StartupService.IsEnabled)
            StartupService.SetEnabled(true);

        BackdropService.EnsureSupportedSettings();
        ApplyTheme();

        // 窗口全部隐藏（仅托盘常驻）时降低卷信息刷新频率，避免空闲时反复读盘
        _mainViewModel.MetadataPollingGate = () =>
            _mainWindow?.IsVisible == true
            || _explorerWindows.Values.Any(window => window.IsVisible);

        RegisterExceptionHandlers();

        // 托盘图标在代码中创建：主托盘常驻，U 盘托盘按设备插拔显隐
        CreateTrayIcons();

        // 第二个实例只会发来一个信号，由本实例弹出「已在运行」的提示窗口
        InstanceBridge.StartListening(OnSecondInstanceDetected);

        SettingsStore.AppearanceChanged += OnAppearanceChanged;
        SettingsStore.SurfaceChanged += OnSurfaceChanged;
        SettingsStore.BehaviorChanged += OnBehaviorChanged;

        // 托盘图标可见性与 U 盘浮层随主窗口列表一起更新
        _mainViewModel.DrivesChanged += OnDrivesChanged;
        // 卷标/格式化后同步已打开的内建文件浏览器
        _mainViewModel.DriveUpdated += OnDriveUpdated;

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // 仅允许托盘「退出」结束进程；关闭主窗口只隐藏，不退出
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            // 启动时不显示主窗口，只保留托盘图标；主窗口在首次需要时创建
            HandleStartupArguments(desktop);

            // 全新安装（没有历史设置文件）且无启动参数时，自动弹出初次引导
            if (!SettingsStore.LoadedFromDisk && (desktop.Args?.Length ?? 0) == 0)
                OpenOobe();
        }

        // 设置文件损坏时不要静默恢复默认值，初始化完成后明确提示用户
        if (SettingsStore.LoadWarning is { } loadWarning)
        {
            SettingsStore.ClearLoadWarning();
            Dispatcher.UIThread.Post(() => ShowMessage("设置文件异常", loadWarning));
        }

        // 自动更新回滚后重启的旧版本：告知用户上次更新未能正常启动
        var startupArgs = (ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Args ?? [];
        if (startupArgs.Contains("--update-rolled-back", StringComparer.OrdinalIgnoreCase))
        {
            Dispatcher.UIThread.Post(() => ShowMessage(
                "已回滚到更新前版本",
                "检测到更新后的版本上次启动未能完成初始化，已自动恢复为更新前的版本。可稍后重试更新。"));
        }

        StartUsbMonitor();

        // 托盘图标可见性要反映启动时已连接的 U 盘，因此启动即枚举一次
        RebuildTrayMenu();
        _mainViewModel.RefreshDrives();

        ScheduleStartupUpdateCheck();

        Log.Info($"FluentUSB 已启动，背景={SettingsStore.Current.Backdrop}，系统={BackdropService.Capabilities.Description}");

        // 托盘与窗口初始化完成，确认本次更新启动健康并清理旧版本备份
        UpdateDeploymentService.ConfirmStartupHealthy();

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// 启动参数：--show 打开主窗口，--settings 打开设置窗口，--oobe 打开初次引导，
    /// --demo 注入示例 U 盘（便于排障与脚本化验证）。
    /// </summary>
    private void HandleStartupArguments(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var args = desktop.Args ?? [];

        var demo = args.Contains("--demo", StringComparer.OrdinalIgnoreCase);
        var explicitShow = args.Contains("--show", StringComparer.OrdinalIgnoreCase);
        var explicitSettings = args.Contains("--settings", StringComparer.OrdinalIgnoreCase);
        var explicitOobe = args.Contains("--oobe", StringComparer.OrdinalIgnoreCase);

        if (demo)
            _mainViewModel.AddDrive(DemoDriveCatalog.Drive);

        // 显式要求重看引导时只打开引导窗口
        if (explicitOobe)
        {
            OpenOobe();
            return;
        }

        // 显式参数优先；都没有时按设置决定是否显示主窗口（默认仅托盘）
        if (explicitShow || demo || (!explicitSettings && SettingsStore.Current.ShowMainWindowOnStartup))
            ShowMainWindow();

        if (explicitSettings)
            OpenSettings();
    }

    private void ApplyTheme()
    {
        RequestedThemeVariant = SettingsStore.Current.Theme switch
        {
            AppTheme.Dark => ThemeVariant.Dark,
            AppTheme.Light => ThemeVariant.Light,
            _ => ThemeVariant.Default,
        };
    }

    // 背景或主题变化：需要重新设置原生窗口效果
    private void OnAppearanceChanged()
    {
        ApplyTheme();

        // 主题切换后 ActualThemeVariant 可能延后更新，等一帧再统一应用
        Dispatcher.UIThread.Post(ApplyAppearanceToAll, DispatcherPriority.Background);
    }

    // 只有底色浓度变化：不重设原生效果，避免拖动滑块时闪烁
    private void OnSurfaceChanged() => ApplySurfaceToAll();

    // 弹窗位置/时长变化：重排已有弹窗
    private void OnBehaviorChanged() => LayoutToasts();

    private void ApplyAppearanceToAll()
    {
        foreach (var window in AppearanceWindows())
        {
            if (window is UsbToastWindow toast)
                toast.ApplyToastAppearance();
            else if (window is PresenterToastWindow presenterToast)
                presenterToast.ApplyToastAppearance();
            else
                BackdropService.Apply(window);
        }
    }

    private void ApplySurfaceToAll()
    {
        foreach (var window in AppearanceWindows())
            BackdropService.ApplySurface(window);
    }

    private IEnumerable<Window> AppearanceWindows()
    {
        if (_mainWindow is not null)
            yield return _mainWindow;

        if (_settingsWindow is not null)
            yield return _settingsWindow;

        if (_oobeWindow is not null)
            yield return _oobeWindow;

        if (_conflictWindow is not null)
            yield return _conflictWindow;

        foreach (var explorer in _explorerWindows.Values)
            yield return explorer;

        foreach (var toast in _usbToasts)
            yield return toast;

        if (_updateToast is not null)
            yield return _updateToast;

        if (_presenterToast is not null)
            yield return _presenterToast;

        foreach (var message in _messageWindows)
            yield return message;
    }

    /// <summary>常驻程序兜底：记录 UI 线程 / 后台任务中未被处理的异常，避免进程无声退出。</summary>
    private void RegisterExceptionHandlers()
    {
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            Log.Error("UI 线程未处理异常", e.Exception);
            e.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Log.Error("进程未处理异常", e.ExceptionObject as Exception);

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Error("未观察的任务异常", e.Exception);
            e.SetObserved();
        };
    }

    /// <summary>按设置延迟检查更新：发现新版本时弹提示窗，失败或已是最新时静默。</summary>
    private void ScheduleStartupUpdateCheck()
    {
        if (!SettingsStore.Current.CheckUpdatesOnStartup)
            return;

        // 延后几秒再查，避免和窗口、托盘初始化抢网络与 UI 线程
        DispatcherTimer.RunOnce(() => _ = CheckForUpdatesOnStartupAsync(), TimeSpan.FromSeconds(3));
    }

    private async Task CheckForUpdatesOnStartupAsync()
    {
        try
        {
            var channel = UpdateService.ResolveChannel(SettingsStore.Current.UpdateChannel);
            var result = await UpdateService.CheckAsync(channel);

            if (!result.Success || !result.IsNewer || result.Latest is null)
                return;

            ShowUpdateToast(result.Latest);
        }
        catch (Exception ex)
        {
            Log.Error("启动时检查更新失败", ex);
        }
    }

    private void ShowUpdateToast(ReleaseInfo release)
    {
        _updateToast?.Dismiss();

        var toast = new UpdateToastWindow(release);
        toast.Closed += (_, _) =>
        {
            if (ReferenceEquals(_updateToast, toast))
                _updateToast = null;
        };

        _updateToast = toast;
        toast.Show();
    }

    /// <summary>启动 U 盘插拔监听与翻页笔识别。</summary>
    private void StartUsbMonitor()
    {
        try
        {
            _presenterService = new PresenterDetectionService();
            _presenterService.PresenterArrived += OnPresenterArrived;

            _usbMonitor = new UsbDeviceMonitor();
            _usbMonitor.DriveArrived += OnUsbDriveArrived;
            _usbMonitor.DriveRemoved += OnUsbDriveRemoved;
            _usbMonitor.HidInterfaceArrived += OnHidInterfaceArrived;
            _usbMonitor.Start();
        }
        catch (Exception ex)
        {
            Log.Error("启动 U 盘监听失败", ex);
        }
    }

    private void OnHidInterfaceArrived(string interfacePath) =>
        _presenterService?.HandleHidArrival(interfacePath);

    private void OnPresenterArrived(PresenterDeviceInfo device)
    {
        _presenterToast?.Dismiss();

        var toast = new PresenterToastWindow(device, action => HandlePresenterAction(device, action));
        toast.Closed += (_, _) =>
        {
            if (ReferenceEquals(_presenterToast, toast))
                _presenterToast = null;
        };

        _presenterToast = toast;
        toast.Show();
    }

    private void HandlePresenterAction(PresenterDeviceInfo device, PresenterToastAction action)
    {
        switch (action)
        {
            case PresenterToastAction.OpenPowerPoint:
                OpenPowerPoint();
                break;

            case PresenterToastAction.ShowDetails:
                ShowMessage("设备信息", device.DetailsText);
                break;

            case PresenterToastAction.CorrectNotPresenter:
                MarkPresenterAsKeyboard(device);
                break;

            case PresenterToastAction.IgnoreDevice:
                AddPresenterToBaseline(device);
                break;
        }
    }

    /// <summary>标记为普通键盘：按型号指纹记住，以后同型号插入都不提示。</summary>
    private void MarkPresenterAsKeyboard(PresenterDeviceInfo device)
    {
        var list = SettingsStore.Current.PresenterIgnoreList;
        if (!list.Any(item => string.Equals(item, device.Fingerprint, StringComparison.OrdinalIgnoreCase)))
        {
            list.Add(device.Fingerprint);
            SettingsStore.NotifyGeneral();
        }

        Log.Info($"用户标记为普通键盘：{device.DisplayName}（{device.Fingerprint}）");
        RefreshSettingsPresenterDevices();
        ShowInfo("已标记为普通键盘", "以后插入这个型号时不再提示。");
    }

    /// <summary>不再提示此设备：把当前物理设备加入基线，以后同一设备插入不提示。</summary>
    private void AddPresenterToBaseline(PresenterDeviceInfo device)
    {
        var list = SettingsStore.Current.PresenterBaseline;
        if (!list.Any(item => string.Equals(item, device.ContainerId, StringComparison.OrdinalIgnoreCase)))
        {
            list.Add(device.ContainerId);
            SettingsStore.NotifyGeneral();
        }

        Log.Info($"用户将设备加入基线：{device.DisplayName}（{device.ContainerId}）");
        RefreshSettingsPresenterDevices();
        ShowInfo("已加入基线", "以后插入此设备时不再提示。");
    }

    private void RefreshSettingsPresenterDevices()
    {
        if (_settingsWindow?.DataContext is SettingsViewModel viewModel)
            viewModel.RefreshPresenterDevices();
    }

    /// <summary>打开最近使用的演示文稿；没有则启动 PowerPoint。</summary>
    private void OpenPowerPoint()
    {
        try
        {
            var recent = FindRecentPowerPointFile();
            if (recent is not null)
            {
                Process.Start(new ProcessStartInfo(recent) { UseShellExecute = true });
                return;
            }

            Process.Start(new ProcessStartInfo("powerpnt.exe") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Error("打开 PowerPoint 失败", ex);
            ShowInfo("无法打开 PowerPoint", "未找到 PowerPoint，请确认已安装 Microsoft Office。");
        }
    }

    private static string? FindRecentPowerPointFile()
    {
        try
        {
            using var office = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Office");
            if (office is null)
                return null;

            foreach (var version in office.GetSubKeyNames()
                         .OrderByDescending(name => name, StringComparer.OrdinalIgnoreCase))
            {
                using var mru = office.OpenSubKey($@"{version}\PowerPoint\File MRU");
                if (mru is null)
                    continue;

                var itemNames = mru.GetValueNames()
                    .Where(name => name.StartsWith("Item ", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(ParseMruIndex);

                foreach (var valueName in itemNames)
                {
                    if (mru.GetValue(valueName) is not string raw)
                        continue;

                    var path = raw.TrimStart('*');
                    var extIndex = path.LastIndexOf(".ppt", StringComparison.OrdinalIgnoreCase);
                    if (extIndex < 0)
                        continue;

                    var end = extIndex + 4;
                    if (end < path.Length && path[end] == 'x')
                        end++;
                    path = path[..end];

                    if (File.Exists(path))
                        return path;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"读取最近演示文稿失败：{ex.Message}");
        }

        return null;
    }

    private static int ParseMruIndex(string name)
    {
        var parts = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 1 && int.TryParse(parts[1], out var index) ? index : int.MaxValue;
    }

    // U 盘插入：弹出提示窗，并同步到主窗口列表
    private void OnUsbDriveArrived(UsbDriveInfo drive)
    {
        _mainViewModel.AddDrive(drive);

        // 自动播放独立于插入弹窗开关：即使关闭了弹窗，也会自动打开 U 盘内容
        var autoOpened = false;
        if (SettingsStore.Current.AutoPlayOnDriveArrival)
            autoOpened = TryAutoOpenExplorer(drive);

        // 用户关闭了插入提示：只更新主窗口列表
        if (!SettingsStore.Current.ShowToastOnDriveArrival)
            return;

        if (autoOpened)
        {
            // 文件浏览器先出，等它首帧渲染稳定后再延迟弹提示，避免两个窗口同时抢界面线程
            DispatcherTimer.RunOnce(
                () => ShowArrivalToast(drive, autoOpened: true),
                TimeSpan.FromMilliseconds(200));
        }
        else
        {
            ShowArrivalToast(drive, autoOpened: false);
        }
    }

    private void ShowArrivalToast(UsbDriveInfo drive, bool autoOpened)
    {
        // 延迟期间可能已关闭弹窗开关或拔出设备
        if (!SettingsStore.Current.ShowToastOnDriveArrival)
            return;

        if (!_mainViewModel.DriveList.Any(
                d => string.Equals(d.DriveLetter, drive.DriveLetter, StringComparison.OrdinalIgnoreCase)))
            return;

        // 同一盘符若已有提示窗（例如快速重插），先收起旧的
        foreach (var existing in _usbToasts.Where(t => t.DriveLetter == drive.DriveLetter).ToArray())
            RemoveToast(existing);

        // 新提示插入到贴边槽位（索引 0），已有提示向远离停靠边的方向避让，形成插入式堆叠
        var toast = new UsbToastWindow(drive, autoOpened: autoOpened);
        toast.Closed += OnToastClosed;
        _usbToasts.Insert(0, toast);
        LayoutToasts();
        toast.Show();
    }

    /// <summary>
    /// 自动播放：尝试打开该 U 盘的内建文件浏览器；
    /// 根目录不可访问或窗口创建失败时返回 false，由插入弹窗兜底提示。
    /// </summary>
    private bool TryAutoOpenExplorer(UsbDriveInfo drive)
    {
        if (drive.IsDemo || !Directory.Exists(drive.RootPath))
        {
            Log.Warn($"自动播放未能打开 {drive.DriveLetter}：根目录不可访问");
            return false;
        }

        try
        {
            OpenExplorer(drive);
            Log.Info($"自动播放已打开 {drive.DriveLetter}");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"自动播放打开 {drive.DriveLetter} 失败", ex);
            return false;
        }
    }

    // 卷标/文件系统变化：同步已打开的文件浏览器
    private void OnDriveUpdated(UsbDriveInfo drive)
    {
        if (_explorerWindows.TryGetValue(drive.DriveLetter, out var window))
            window.UpdateDriveInfo(drive);
    }

    // U 盘拔出：收起对应提示窗与文件浏览器，并从主窗口列表移除
    private void OnUsbDriveRemoved(string driveLetter)
    {
        // 主动弹出后系统移除事件可能缺失，这里同步监听器状态，保证同盘符能再次被识别
        _usbMonitor?.ForgetDrive(driveLetter);

        _mainViewModel.RemoveDrive(driveLetter);

        var toast = _usbToasts.FirstOrDefault(t => t.DriveLetter == driveLetter);
        if (toast is not null)
            RemoveToast(toast);

        if (_explorerWindows.Remove(driveLetter, out var explorer))
            explorer.Close();
    }

    private void OnToastClosed(object? sender, EventArgs e)
    {
        if (sender is not UsbToastWindow toast)
            return;

        toast.Closed -= OnToastClosed;

        // 只有当前仍在列表中时才处理（退场动画期间可能已被移除）
        if (_usbToasts.Remove(toast))
            LayoutToasts();
    }

    private void RemoveToast(UsbToastWindow toast)
    {
        if (!_usbToasts.Remove(toast))
            return;

        toast.Dismiss();
        LayoutToasts();
    }

    /// <summary>重排提示窗的叠放序号，避免关闭一个后留下空位或位置错乱。</summary>
    private void LayoutToasts()
    {
        for (var i = 0; i < _usbToasts.Count; i++)
            _usbToasts[i].SetSlot(i);
    }

    /// <summary>
    /// 第二个实例启动时：弹出「已在运行」提示窗口。
    /// 窗口已存在时只把它提到前面，避免重复叠窗。
    /// </summary>
    private void OnSecondInstanceDetected()
    {
        if (_conflictWindow is not null)
        {
            _conflictWindow.Activate();
            return;
        }

        var window = new InstanceConflictWindow();
        window.Closed += (_, _) => _conflictWindow = null;
        _conflictWindow = window;
        window.Show();
        window.Activate();
    }

    /// <summary>关闭当前实例并拉起新进程（新进程会等本进程退出后再接管单实例互斥体）。</summary>
    internal void RestartApplication()
    {
        var exe = Environment.ProcessPath;
        if (exe is null)
        {
            Log.Error("重新启动失败：无法获取当前程序路径");
            return;
        }

        // 先把尚未落盘的设置写完，新进程启动时会立即读取
        SettingsStore.SaveNow();

        try
        {
            Process.Start(new ProcessStartInfo(exe, $"--relaunch {Environment.ProcessId}")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            Log.Error("重新启动失败", ex);
            return;
        }

        Log.Info("用户选择重新启动程序");
        _usbMonitor?.Dispose();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            if (_mainWindow is not null)
                _mainWindow.AllowRealClose = true;
            desktop.Shutdown();
        }
    }

    /// <summary>
    /// 首次开启 UIA 置顶时执行一次管理员准备：复制到 Program Files、写入 uiAccess 清单、
    /// 生成本机自签名证书并签名，然后以普通权限重启到已签名的 UIA 副本；之后不再要求管理员权限。
    /// 只有准备成功且成功启动副本时才写入 UIA 置顶设置，取消或失败保持原设置不变。
    /// </summary>
    internal async Task<bool> RestartApplicationElevatedAsync()
    {
        var prepared = await UiaAccessService.PrepareAsync();
        if (!prepared)
        {
            ShowInfo("未能完成 UIA 准备", "已取消管理员授权或准备失败，UIA 置顶将保持原设置。可以稍后在设置中重新选择 UIA 置顶再试。");
            return false;
        }

        var previousLevel = SettingsStore.Current.ToastWindowLevel;
        var previousPrompted = SettingsStore.Current.UiaAdminPrompted;

        // 先写入 UIA 设置再启动副本，保证新实例读到 UIA 置顶层级
        SettingsStore.Current.ToastWindowLevel = ToastWindowLevel.UIAccess;
        SettingsStore.Current.UiaAdminPrompted = true;
        SettingsStore.NotifyZOrder();

        if (!UiaAccessService.StartInstalledCopy($"--relaunch {Environment.ProcessId} --uia"))
        {
            // 启动失败：回滚设置，避免停留在没有令牌的 UIA 置顶状态
            SettingsStore.Current.ToastWindowLevel = previousLevel;
            SettingsStore.Current.UiaAdminPrompted = previousPrompted;
            SettingsStore.NotifyZOrder();
            ShowInfo("未能启动 UIA 版本", "UIA 版本已准备好，但启动失败，当前仍使用原来的窗口层级。");
            return false;
        }

        SettingsStore.SaveNow();
        Log.Info("UIA 版本准备完成，重启到已签名的 UIA 副本");
        _usbMonitor?.Dispose();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            if (_mainWindow is not null)
                _mainWindow.AllowRealClose = true;
            desktop.Shutdown();
        }

        return true;
    }

    /// <summary>
    /// 创建两个托盘图标：主程序图标只承载运行相关菜单，
    /// U 盘图标仅在插入设备时出现，点击弹出自绘信息浮层。
    /// </summary>
    private void CreateTrayIcons()
    {
        _mainTray = new TrayIcon
        {
            Icon = LoadTrayIcon("avares://FluentUSB/Assets/app.ico"),
            ToolTipText = "FluentUSB",
        };
        _mainTray.Clicked += OnTrayIconClicked;

        _usbTray = new TrayIcon
        {
            Icon = LoadUsbTrayIcon(),
            ToolTipText = "U 盘",
            IsVisible = false,
        };
        _usbTray.Clicked += (_, _) => ShowUsbTrayFlyout();

        // 任务栏明暗变化时切换白/黑线条版本，保证两种主题下都清晰
        SystemThemeWatcher.Changed += OnSystemThemeChanged;
        SystemThemeWatcher.Start();

        // 右键无法直接收到通知：保留一个菜单入口，点开后仍然是同一个自绘浮层
        var usbMenu = new NativeMenu();
        usbMenu.Items.Add(CreateMenuItem("打开 U 盘面板",
            () => Dispatcher.UIThread.Post(ShowUsbTrayFlyout, DispatcherPriority.Input)));
        _usbTray.Menu = usbMenu;

        TrayIcon.SetIcons(this, new TrayIcons { _mainTray, _usbTray });

        // Avalonia 自带的托盘菜单本身也是一个 Window（TrayPopupRoot），
        // 一并纳入外部点击兜底，避免菜单偶尔残留。
        Window.WindowOpenedEvent.AddClassHandler(typeof(Window), (sender, _) =>
        {
            if (sender is Window window
                && window.GetType().Name.Contains("TrayPopupRoot", StringComparison.Ordinal))
            {
                TrayPopupDismisser.Track(window);
            }
        });
    }

    private static WindowIcon? LoadTrayIcon(string assetUri)
    {
        try
        {
            using var stream = Avalonia.Platform.AssetLoader.Open(new Uri(assetUri));
            return new WindowIcon(stream);
        }
        catch (Exception ex)
        {
            Log.Error($"加载托盘图标失败：{assetUri}", ex);
            return null;
        }
    }

    /// <summary>深色任务栏用白线图标，浅色任务栏用黑线图标。</summary>
    private static WindowIcon? LoadUsbTrayIcon() => LoadTrayIcon(SystemThemeWatcher.IsLightTaskbar
        ? "avares://FluentUSB/Assets/tray-usb-black.ico"
        : "avares://FluentUSB/Assets/tray-usb-white.ico");

    private void OnSystemThemeChanged()
    {
        if (_usbTray is not null)
            _usbTray.Icon = LoadUsbTrayIcon();
    }

    // 托盘左键：按设置执行（显示主窗口 / 打开托盘菜单 / 打开设置 / 无操作）
    private void OnTrayIconClicked(object? sender, EventArgs e)
    {
        switch (SettingsStore.Current.TrayClickAction)
        {
            case TrayClickAction.OpenTrayMenu:
                OpenTrayMenu();
                break;
            case TrayClickAction.OpenSettings:
                OpenSettings();
                break;
            case TrayClickAction.None:
                break;
            default:
                ShowMainWindow();
                break;
        }
    }

    /// <summary>
    /// 左键打开主托盘菜单：复用 Avalonia Win32 托盘实现里右键菜单的弹出逻辑。
    /// 该入口未公开，反射失败时退回到显示主窗口，避免左键无响应。
    /// </summary>
    private void OpenTrayMenu()
    {
        if (_mainTray is not null && TryShowTrayMenu(_mainTray))
            return;

        ShowMainWindow();
    }

    private static bool TryShowTrayMenu(TrayIcon tray)
    {
        try
        {
            var trayType = typeof(TrayIcon);
            var impl = trayType
                .GetProperty("Impl", BindingFlags.Instance | BindingFlags.NonPublic)?
                .GetValue(tray)
                ?? trayType.GetField("_impl", BindingFlags.Instance | BindingFlags.NonPublic)?
                    .GetValue(tray);

            var showMenu = impl?.GetType().GetMethod(
                "OnRightClicked", BindingFlags.Instance | BindingFlags.NonPublic);
            if (impl is null || showMenu is null)
            {
                Log.Error("打开托盘菜单失败：未找到 Avalonia 托盘菜单入口");
                return false;
            }

            showMenu.Invoke(impl, null);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("打开托盘菜单失败", ex);
            return false;
        }
    }

    // U 盘插拔：只同步 U 盘托盘可见性与浮层，主托盘菜单内容是固定的
    private void OnDrivesChanged()
    {
        UpdateUsbTray();
    }

    /// <summary>主托盘菜单只保留程序运行相关的项，U 盘信息交给独立的托盘图标。</summary>
    private void RebuildTrayMenu()
    {
        if (_mainTray is null)
            return;

        var menu = new NativeMenu();
        menu.Items.Add(CreateMenuItem("显示主窗口", ShowMainWindow));
        menu.Items.Add(CreateMenuItem("设置", () => OpenSettings()));
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(CreateMenuItem("退出", ExitApplication));
        _mainTray.Menu = menu;
    }

    /// <summary>有 U 盘时显示 U 盘托盘图标；全部拔出后隐藏并收起浮层。</summary>
    private void UpdateUsbTray()
    {
        if (_usbTray is null)
            return;

        var count = _mainViewModel.DriveList.Count;
        _usbTray.IsVisible = count > 0;
        _usbTray.ToolTipText = count switch
        {
            0 => "U 盘",
            1 => "1 个 U 盘已连接",
            _ => $"{count} 个 U 盘已连接",
        };

        if (count == 0)
        {
            _usbTrayWindow?.Close();
            _usbTrayWindow = null;
        }
    }

    /// <summary>在光标附近弹出 U 盘信息浮层；重复点击时先收起。</summary>
    private void ShowUsbTrayFlyout()
    {
        if (_mainViewModel.DriveList.Count == 0)
            return;

        if (_usbTrayWindow is { IsVisible: true } open)
        {
            open.Close();
            return;
        }

        var window = new UsbTrayWindow
        {
            DataContext = _mainViewModel,
        };
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_usbTrayWindow, window))
                _usbTrayWindow = null;
        };

        _usbTrayWindow = window;
        window.Show();
        TrayPopupDismisser.Track(window);
    }

    private static NativeMenuItem CreateMenuItem(string header, Action action)
    {
        var item = new NativeMenuItem(header);
        item.Click += (_, _) => action();
        return item;
    }

    private void ExitApplication()
    {
        Log.Info("用户从托盘退出程序");

        SettingsStore.SaveNow();
        _usbMonitor?.Dispose();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            if (_mainWindow is not null)
                _mainWindow.AllowRealClose = true;
            desktop.Shutdown();
        }
    }

    /// <summary>安全弹出 U 盘；失败时弹说明窗口（成功则等系统移除事件自动收敛界面）。</summary>
    internal async Task EjectDriveAsync(UsbDriveInfo drive, Window? owner = null)
    {
        // 示例盘没有真实设备，直接从列表移除并关闭其文件窗口即可
        if (drive.IsDemo)
        {
            _mainViewModel.RemoveDrive(drive.DriveLetter);

            if (_explorerWindows.Remove(drive.DriveLetter, out var demoExplorer))
                demoExplorer.Close();

            Log.Info("已移除示例 U 盘");
            return;
        }

        Log.Info($"请求安全弹出 {drive.DriveLetter}");

        UsbEjectService.EjectResult result;
        try
        {
            result = await Task.Run(() => UsbEjectService.TryEject(drive.DriveLetter));
        }
        catch (Exception ex)
        {
            Log.Error($"弹出 {drive.DriveLetter} 失败", ex);
            ShowMessage("无法弹出 U 盘", "弹出过程中出现异常，请稍后重试。", owner);
            return;
        }

        Log.Info($"弹出 {drive.DriveLetter}：{result.Message}");

        if (result.Success)
        {
            // 主动收敛界面：不依赖系统移除事件，避免事件缺失时列表与文件窗口残留
            OnUsbDriveRemoved(drive.DriveLetter);

            // 成功提示走系统通知；拿不到托盘图标时回退到应用内小窗
            var message = $"{drive.DriveLetter} {drive.DisplayName} 已安全弹出，现在可以拔出设备。";
            if (_mainTray is null || !SystemToast.TryShow(_mainTray, "已安全弹出", message))
                ShowInfo("已安全弹出", message);
            return;
        }

        ShowMessage("无法弹出 U 盘", result.Message,
            owner ?? (_mainWindow is { IsVisible: true } ? _mainWindow : null));
    }

    internal void ShowMessage(string title, string message, Window? owner = null)
    {
        var window = new MessageWindow(title, message);
        window.Closed += (_, _) => _messageWindows.Remove(window);
        _messageWindows.Add(window);

        if (owner is { IsVisible: true })
            _ = window.ShowDialog(owner);
        else
            window.Show();
    }

    /// <summary>非模态、自动关闭的成功提示，不打断用户后续操作。</summary>
    internal void ShowInfo(string title, string message)
    {
        var window = new MessageWindow(title, message, TimeSpan.FromSeconds(3.5));
        window.Closed += (_, _) => _messageWindows.Remove(window);
        _messageWindows.Add(window);
        window.Show();
    }

    internal void ShowMainWindow()
    {
        _mainWindow ??= new MainWindow
        {
            DataContext = _mainViewModel,
        };

        _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized)
            _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();

        // 打开窗口时校正一次列表，避免漏收事件或启动时盘尚未就绪
        _mainViewModel.RefreshDrives();
    }

    /// <summary>当前已连接的真实 U 盘快照（不含示例盘）。</summary>
    internal IReadOnlyList<UsbDriveInfo> GetConnectedUsbDrives() =>
        _mainViewModel.DriveList
            .Where(vm => !vm.Drive.IsDemo)
            .Select(vm => vm.Drive)
            .ToList();

    private const string SystemLocationExplorerKey = "__SYSTEM_LOCATION__";

    /// <summary>打开设置中的「主窗口打开位置」；同一窗口只保留一个实例。</summary>
    internal void OpenSystemLocation()
    {
        var path = SettingsStore.Current.SystemLocationPath;
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            ShowMessage("无法打开系统位置", "设置中的主窗口打开位置不存在，请在设置中重新选择文件夹。", _mainWindow);
            return;
        }

        if (_explorerWindows.TryGetValue(SystemLocationExplorerKey, out var existing))
        {
            if (string.Equals(existing.RootPath, path, StringComparison.OrdinalIgnoreCase))
            {
                if (!existing.IsVisible)
                    existing.Show();

                existing.WindowState = WindowState.Normal;
                existing.Activate();
                return;
            }

            _explorerWindows.Remove(SystemLocationExplorerKey);
            existing.Close();
        }

        var window = new FileExplorerWindow(path);
        window.Closed += (_, _) =>
        {
            if (_explorerWindows.TryGetValue(SystemLocationExplorerKey, out var current)
                && ReferenceEquals(current, window))
                _explorerWindows.Remove(SystemLocationExplorerKey);
        };
        _explorerWindows[SystemLocationExplorerKey] = window;

        window.Show();
        window.Activate();
    }

    /// <summary>
    /// 打开某个 U 盘的内建文件浏览器；同一盘符只保留一个窗口。
    /// </summary>
    internal void OpenExplorer(UsbDriveInfo drive)
    {
        if (_explorerWindows.TryGetValue(drive.DriveLetter, out var existing))
        {
            if (!existing.IsVisible)
                existing.Show();

            existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }

        var window = new FileExplorerWindow(drive);
        window.Closed += (_, _) =>
        {
            // 盘符可能在窗口关闭前被复用（弹出后重插并重新打开），只移除自己
            if (_explorerWindows.TryGetValue(drive.DriveLetter, out var current)
                && ReferenceEquals(current, window))
                _explorerWindows.Remove(drive.DriveLetter);
        };
        _explorerWindows[drive.DriveLetter] = window;

        window.Show();
        window.Activate();
    }

    /// <summary>打开初次引导窗口（全新安装自动弹出；设置「通用」或 --oobe 可重新打开）。</summary>
    internal void OpenOobe()
    {
        if (_oobeWindow is not null)
        {
            if (!_oobeWindow.IsVisible)
                _oobeWindow.Show();

            _oobeWindow.WindowState = WindowState.Normal;
            _oobeWindow.Activate();
            return;
        }

        var window = new OobeWindow { DataContext = new OobeViewModel() };
        window.Closed += (_, _) => _oobeWindow = null;
        _oobeWindow = window;

        window.Show();
        window.Activate();
    }

    /// <summary>打开设置窗口（托盘菜单、主窗口齿轮与更新提示共用同一个实例）。</summary>
    internal void OpenSettings(int sectionIndex = SettingsViewModel.SectionAppearance)
    {
        if (_settingsWindow is not null)
        {
            if (_settingsWindow.DataContext is SettingsViewModel viewModel)
                viewModel.SectionIndex = sectionIndex;

            if (!_settingsWindow.IsVisible)
                _settingsWindow.Show();

            _settingsWindow.WindowState = WindowState.Normal;
            _settingsWindow.Activate();
            return;
        }

        var window = new SettingsWindow
        {
            DataContext = new SettingsViewModel { SectionIndex = sectionIndex },
        };
        window.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow = window;

        window.Show();
        window.Activate();
    }
}
