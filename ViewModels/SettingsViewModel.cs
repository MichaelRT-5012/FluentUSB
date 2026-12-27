using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FluentUSB.Models;
using FluentUSB.Services;

namespace FluentUSB.ViewModels;

/// <summary>设置页里的一个背景效果选项。</summary>
public sealed class BackdropOptionViewModel : ObservableObject
{
    private readonly Action<BackdropKind> _select;
    private bool _isSelected;

    public BackdropOptionViewModel(BackdropKind kind, bool supported, Action<BackdropKind> select)
    {
        Kind = kind;
        IsSupported = supported;
        _select = select;

        Title = BackdropCatalog.Title(kind);
        Description = BackdropCatalog.Description(kind);
        Note = supported
            ? string.Empty
            : BackdropCatalog.Requirement(kind);
    }

    public BackdropKind Kind { get; }

    public bool IsSupported { get; }

    public string Title { get; }

    public string Description { get; }

    public string Note { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (!SetProperty(ref _isSelected, value) || !value)
                return;

            _select(Kind);
        }
    }
}

/// <summary>
/// 设置页视图模型：所有修改即时生效并持久化。
/// </summary>
public partial class SettingsViewModel : ObservableObject
{
    /// <summary>侧边栏分类序号（与视图中的面板/导航按钮一一对应）。</summary>
    public const int SectionGeneral = 0;

    public const int SectionAppearance = 1;

    public const int SectionUpdate = 2;

    public const int SectionAbout = 3;

    private bool _synchronizing;

    /// <summary>开启翻页笔提示或重新录入基线时请求弹窗（由设置窗口提供模态对话框）。</summary>
    public Func<Task<bool>>? BaselineRequested;

    /// <summary>选择 UIA 置顶时请求显示管理员引导窗（由设置窗口提供模态对话框）。</summary>
    public Func<Task<bool>>? UiaGuideRequested;

    public SettingsViewModel()
    {
        var settings = SettingsStore.Current;
        var capabilities = BackdropService.Capabilities;
        _systemLocationPath = settings.SystemLocationPath;
        _presenterToastEnabled = settings.PresenterToastEnabled;
        Updates = new UpdateViewModel();

        foreach (var kind in Enum.GetValues<BackdropKind>())
        {
            BackdropOptions.Add(new BackdropOptionViewModel(
                kind,
                capabilities.IsSupported(kind),
                SelectBackdrop));

            ToastBackdropOptions.Add(new BackdropOptionViewModel(
                kind,
                capabilities.IsSupported(kind),
                SelectToastBackdrop));
        }

        var build = capabilities.Build;
        SystemText = $"{(build >= 22000 ? "Windows 11" : "Windows 10")}（内部版本 {build}）";
        SettingsFilePath = SettingsStore.SettingsFilePath;
        SettingsFolderPath = Path.GetDirectoryName(SettingsStore.SettingsFilePath) ?? string.Empty;
        LogFolderPath = Log.DirectoryPath;

        // 正式版/Beta 取 tag 版本；nightly 构建显示注入的 Nightly 标签
        VersionText = $"版本 {UpdateService.CurrentBuild.DisplayVersion}";

        // 便于确认当前运行的是哪次构建
        try
        {
            var exe = Environment.ProcessPath;
            BuildText = exe is null
                ? "未知"
                : $"构建于 {File.GetLastWriteTime(exe):yyyy-MM-dd HH:mm}";
        }
        catch (Exception)
        {
            // 读不到 exe 时间戳不影响设置页，只是显示"未知"
            BuildText = "未知";
        }

        _startWithWindows = StartupService.IsEnabled;
        _showMainWindowOnStartup = settings.ShowMainWindowOnStartup;
        _showToastOnArrival = settings.ShowToastOnDriveArrival;
        _autoPlayOnDriveArrival = settings.AutoPlayOnDriveArrival;
        _showFileThumbnails = settings.ShowFileThumbnails;
        _openFoldersWithSingleClick = settings.OpenFoldersWithSingleClick;
        _visualEffectsIndex = (int)settings.VisualEffects;
        _autoPlayToastDurationSeconds = settings.AutoPlayToastDurationSeconds;
        _presenterToastDurationSeconds = settings.PresenterToastDurationSeconds;
        _trayClickIndex = (int)settings.TrayClickAction;
        _surfaceOpacityPercent = Math.Round(settings.SurfaceOpacity * 100);
        _toastOpacityPercent = Math.Round(settings.ToastOpacity * 100);
        _toastStyleIndex = (int)settings.ToastStyle;
        _themeIndex = (int)settings.Theme;
        _popupPositionIndex = (int)settings.PopupPosition;
        _popupDurationSeconds = settings.PopupDurationSeconds;
        _windowLevelIndex = (int)settings.ToastWindowLevel;
        _topmostRefreshIndex = (int)settings.TopmostRefreshMode;

        SyncSelection(settings.Backdrop);
        SyncToastSelection(settings.ToastBackdrop);
        UpdateOpacityAvailability();
        RefreshPresenterDevices();
    }

    public ObservableCollection<BackdropOptionViewModel> BackdropOptions { get; } = [];

    /// <summary>插入弹窗的可选背景效果（仅整窗式生效）。</summary>
    public ObservableCollection<BackdropOptionViewModel> ToastBackdropOptions { get; } = [];

    /// <summary>当前连接的键盘类 HID 设备列表（翻页笔设置页展示）。</summary>
    public ObservableCollection<PresenterDeviceItemViewModel> PresenterDevices { get; } = [];

    /// <summary>「更新」分类的状态与操作。</summary>
    public UpdateViewModel Updates { get; }

    /// <summary>插入翻页笔时是否提示；默认关闭，首次开启会引导录入键盘基线。</summary>
    [ObservableProperty]
    private bool _presenterToastEnabled;

    public string PresenterBaselineSummary =>
        SettingsStore.Current.PresenterBaseline.Count == 0
            ? "尚未录入基线；开启时会引导录入"
            : $"已记录 {SettingsStore.Current.PresenterBaseline.Count} 个基线设备";

    public bool HasPresenterDevices => PresenterDevices.Count > 0;

    public bool IsPresenterDeviceListEmpty => PresenterDevices.Count == 0;

    /// <summary>侧边栏当前分类：0 通用 / 1 外观 / 2 更新 / 3 关于。</summary>
    [ObservableProperty]
    private int _sectionIndex = SectionAppearance;

    /// <summary>「背景效果」卡片是否展开；默认收起，点击标题行后展开。</summary>
    [ObservableProperty]
    private bool _isBackdropExpanded;

    /// <summary>是否随 Windows 登录自动启动（实际状态以注册表为准）。</summary>
    [ObservableProperty]
    private bool _startWithWindows;

    /// <summary>启动时是否显示主窗口；关闭时仅保留托盘图标。</summary>
    [ObservableProperty]
    private bool _showMainWindowOnStartup;

    /// <summary>插入 U 盘时是否弹出提示卡片。</summary>
    [ObservableProperty]
    private bool _showToastOnArrival;

    /// <summary>插入 U 盘时是否自动打开文件浏览器。</summary>
    [ObservableProperty]
    private bool _autoPlayOnDriveArrival;

    /// <summary>文件浏览器中是否为文件显示缩略图。</summary>
    [ObservableProperty]
    private bool _showFileThumbnails;

    /// <summary>文件浏览器中单击文件夹直接进入。</summary>
    [ObservableProperty]
    private bool _openFoldersWithSingleClick;

    /// <summary>视觉效果档位：0 关闭 / 1 轻量 / 2 标准 / 3 华丽。</summary>
    [ObservableProperty]
    private int _visualEffectsIndex;

    public string VisualEffectsDescription => VisualEffectsIndex switch
    {
        (int)VisualEffectsLevel.Off => "仅保留基础底色与文字，不启用装饰效果",
        (int)VisualEffectsLevel.Light => "高光描边、图标底色等纯绘制效果",
        (int)VisualEffectsLevel.Standard => "加入悬停浮起、局部发光与轻量动效",
        _ => "环境光斑、跟随高光、玻璃卡片与完整动效",
    };

    /// <summary>当前环境自动精简效果时的说明文字（远程桌面/关闭系统动画/触屏）。</summary>
    public string VisualEffectsNote => VisualEffectsService.NoteText;

    /// <summary>窗口激活或环境变化后刷新降级说明。</summary>
    public void RefreshVisualEffectsNote() => OnPropertyChanged(nameof(VisualEffectsNote));

    partial void OnVisualEffectsIndexChanged(int value)
    {
        OnPropertyChanged(nameof(VisualEffectsDescription));
        OnPropertyChanged(nameof(VisualEffectsNote));

        if (_synchronizing || !Enum.IsDefined(typeof(VisualEffectsLevel), value))
            return;

        SettingsStore.Current.VisualEffects = (VisualEffectsLevel)value;
        SettingsStore.NotifyVisualEffects();
    }

    /// <summary>自动播放成功后的提示弹窗停留时长（秒）。</summary>
    [ObservableProperty]
    private double _autoPlayToastDurationSeconds;

    /// <summary>翻页笔提示弹窗的停留时长（秒）。</summary>
    [ObservableProperty]
    private double _presenterToastDurationSeconds;

    /// <summary>提示弹窗层级：0 普通窗口 / 1 普通置顶 / 2 UIA 置顶。</summary>
    [ObservableProperty]
    private int _windowLevelIndex;

    /// <summary>置顶保持：0 层级变化 / 1 前台变化 / 2 每200ms / 3 每50ms / 4 关闭。</summary>
    [ObservableProperty]
    private int _topmostRefreshIndex;

    public bool IsTopmostRefreshEnabled => WindowLevelIndex != (int)ToastWindowLevel.NormalWindow;

    public bool UiaStatusVisible => WindowLevelIndex == (int)ToastWindowLevel.UIAccess;

    public bool UiaPrepareVisible =>
        WindowLevelIndex == (int)ToastWindowLevel.UIAccess && !ToastZOrderKeeper.HasUIAccessToken;

    public string UiaStatusText => ToastZOrderKeeper.HasUIAccessToken
        ? "当前状态：已获得 UIA 令牌"
        : "当前状态：未获得 UIA 令牌（将回退普通置顶）";

    /// <summary>单击托盘图标行为：0 显示主窗口 / 1 打开托盘菜单 / 2 打开设置 / 3 无操作。</summary>
    [ObservableProperty]
    private int _trayClickIndex;

    public bool IsGeneralSection => SectionIndex == SectionGeneral;

    public bool IsAppearanceSection => SectionIndex == SectionAppearance;

    public bool IsUpdateSection => SectionIndex == SectionUpdate;

    public bool IsAboutSection => SectionIndex == SectionAbout;

    public string SectionTitle => SectionIndex switch
    {
        SectionGeneral => "通用",
        SectionUpdate => "更新",
        SectionAbout => "关于",
        _ => "外观",
    };

    public string SectionDescription => SectionIndex switch
    {
        SectionGeneral => "启动方式与系统集成",
        SectionUpdate => "版本检查与更新频道",
        SectionAbout => "版本信息与运行环境",
        _ => "窗口背景、主题与插入提示",
    };

    public string VersionText { get; }

    public string SystemText { get; }

    /// <summary>当前可执行文件的构建时间，便于确认是否运行的是最新版本。</summary>
    public string BuildText { get; }

    public string SettingsFilePath { get; }

    /// <summary>设置文件所在目录，供「打开」按钮直接打开。</summary>
    public string SettingsFolderPath { get; }

    public string LogFolderPath { get; }

    partial void OnSectionIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsGeneralSection));
        OnPropertyChanged(nameof(IsAppearanceSection));
        OnPropertyChanged(nameof(IsUpdateSection));
        OnPropertyChanged(nameof(IsAboutSection));
        OnPropertyChanged(nameof(SectionTitle));
        OnPropertyChanged(nameof(SectionDescription));

        if (value == SectionGeneral)
            RefreshPresenterDevices();
    }

    partial void OnPresenterToastEnabledChanged(bool value)
    {
        if (_synchronizing)
            return;

        if (!value)
        {
            SettingsStore.Current.PresenterToastEnabled = false;
            SettingsStore.NotifyGeneral();
            return;
        }

        _ = EnablePresenterAsync();
    }

    private async Task EnablePresenterAsync()
    {
        var settings = SettingsStore.Current;
        if (settings.PresenterBaseline.Count == 0 && BaselineRequested is not null)
        {
            var recorded = await BaselineRequested();
            if (!recorded)
            {
                _synchronizing = true;
                PresenterToastEnabled = false;
                _synchronizing = false;
                return;
            }
        }

        settings.PresenterToastEnabled = true;
        SettingsStore.NotifyGeneral();
        RefreshPresenterDevices();
    }

    /// <summary>重新枚举当前键盘类设备并刷新设置页列表。</summary>
    public void RefreshPresenterDevices()
    {
        var records = PresenterDeviceCatalog.EnumerateCurrentKeyboards();

        PresenterDevices.Clear();
        foreach (var record in records)
            PresenterDevices.Add(new PresenterDeviceItemViewModel(record.Info, record.IsInBaseline, record.IsIgnored));

        OnPropertyChanged(nameof(PresenterBaselineSummary));
        OnPropertyChanged(nameof(HasPresenterDevices));
        OnPropertyChanged(nameof(IsPresenterDeviceListEmpty));
    }

    /// <summary>标记 / 取消标记某个设备为普通键盘（按型号指纹加入或移出忽略名单）。</summary>
    public void TogglePresenterIgnore(PresenterDeviceItemViewModel item)
    {
        var list = SettingsStore.Current.PresenterIgnoreList;
        var fingerprint = item.Info.Fingerprint;
        var existing = list.FirstOrDefault(entry => string.Equals(entry, fingerprint, StringComparison.OrdinalIgnoreCase));

        if (existing is not null)
            list.Remove(existing);
        else
            list.Add(fingerprint);

        SettingsStore.NotifyGeneral();

        foreach (var device in PresenterDevices)
        {
            var ignored = list.Any(entry => string.Equals(entry, device.Info.Fingerprint, StringComparison.OrdinalIgnoreCase));
            device.Update(device.IsInBaseline, ignored);
        }
    }

    partial void OnStartWithWindowsChanged(bool value)
    {
        if (_synchronizing)
            return;

        if (StartupService.SetEnabled(value))
        {
            Log.Info(value ? "已开启开机自启" : "已关闭开机自启");
            return;
        }

        // 注册表不可写：把开关拨回实际状态，避免界面与实际不一致
        Log.Warn("修改开机自启失败，已回退开关状态");
        _synchronizing = true;
        StartWithWindows = !value;
        _synchronizing = false;
    }

    partial void OnShowMainWindowOnStartupChanged(bool value)
    {
        if (_synchronizing)
            return;

        SettingsStore.Current.ShowMainWindowOnStartup = value;
        SettingsStore.NotifyGeneral();
    }

    partial void OnSystemLocationPathChanged(string value)
    {
        if (_synchronizing || string.IsNullOrWhiteSpace(value))
            return;

        SettingsStore.Current.SystemLocationPath = value;
        SettingsStore.NotifyGeneral();
    }

    partial void OnShowToastOnArrivalChanged(bool value)
    {
        if (_synchronizing)
            return;

        SettingsStore.Current.ShowToastOnDriveArrival = value;
        SettingsStore.NotifyToast();
    }

    partial void OnAutoPlayOnDriveArrivalChanged(bool value)
    {
        if (_synchronizing)
            return;

        SettingsStore.Current.AutoPlayOnDriveArrival = value;
        SettingsStore.NotifyGeneral();
    }

    partial void OnShowFileThumbnailsChanged(bool value)
    {
        if (_synchronizing)
            return;

        SettingsStore.Current.ShowFileThumbnails = value;
        SettingsStore.NotifyThumbnail();
    }

    partial void OnOpenFoldersWithSingleClickChanged(bool value)
    {
        if (_synchronizing)
            return;

        SettingsStore.Current.OpenFoldersWithSingleClick = value;
        SettingsStore.NotifyGeneral();
    }

    partial void OnAutoPlayToastDurationSecondsChanged(double value)
    {
        if (_synchronizing)
            return;

        SettingsStore.Current.AutoPlayToastDurationSeconds = Math.Clamp(value, 1, 10);
        SettingsStore.NotifyBehavior();
    }

    partial void OnPresenterToastDurationSecondsChanged(double value)
    {
        if (_synchronizing)
            return;

        SettingsStore.Current.PresenterToastDurationSeconds = Math.Clamp(value, 2, 30);
        SettingsStore.NotifyBehavior();
    }

    partial void OnWindowLevelIndexChanged(int value)
    {
        if (_synchronizing || !Enum.IsDefined(typeof(ToastWindowLevel), value))
            return;

        var level = (ToastWindowLevel)value;
        if (level == ToastWindowLevel.UIAccess
            && !ToastZOrderKeeper.HasUIAccessToken)
        {
            _ = ConfirmUiaAsync();
            return;
        }

        ApplyWindowLevel(level);
    }

    private async Task ConfirmUiaAsync()
    {
        var confirmed = UiaGuideRequested is not null && await UiaGuideRequested();
        if (!confirmed)
        {
            SyncWindowLevelIndex();
            return;
        }

        var app = Application.Current as App;
        var restarted = app is not null && await app.RestartApplicationElevatedAsync();
        if (!restarted)
        {
            // 取消 UAC 或准备失败：恢复界面层级，设置保持原值，下次选择 UIA 置顶会重新进入引导
            SyncWindowLevelIndex();
            NotifyUiaState();
        }
    }

    private void SyncWindowLevelIndex()
    {
        _synchronizing = true;
        WindowLevelIndex = (int)SettingsStore.Current.ToastWindowLevel;
        _synchronizing = false;
    }

    private void ApplyWindowLevel(ToastWindowLevel level)
    {
        SettingsStore.Current.ToastWindowLevel = level;
        SettingsStore.NotifyZOrder();
        NotifyUiaState();
    }

    /// <summary>手动重新执行一次 UIA 版本准备（例如更新后丢失签名或清单时）。</summary>
    public async Task RetryUiaPreparationAsync()
    {
        if (UiaGuideRequested is null || !await UiaGuideRequested())
            return;

        var app = Application.Current as App;
        if (app is null || !await app.RestartApplicationElevatedAsync())
        {
            SyncWindowLevelIndex();
            NotifyUiaState();
        }
    }

    private void NotifyUiaState()
    {
        OnPropertyChanged(nameof(IsTopmostRefreshEnabled));
        OnPropertyChanged(nameof(UiaStatusVisible));
        OnPropertyChanged(nameof(UiaPrepareVisible));
        OnPropertyChanged(nameof(UiaStatusText));
    }

    partial void OnTopmostRefreshIndexChanged(int value)
    {
        if (_synchronizing || !Enum.IsDefined(typeof(TopmostRefreshMode), value))
            return;

        SettingsStore.Current.TopmostRefreshMode = (TopmostRefreshMode)value;
        SettingsStore.NotifyZOrder();
    }

    partial void OnTrayClickIndexChanged(int value)
    {
        if (_synchronizing || !Enum.IsDefined(typeof(TrayClickAction), value))
            return;

        SettingsStore.Current.TrayClickAction = (TrayClickAction)value;
        SettingsStore.NotifyGeneral();
    }

    /// <summary>主窗口「打开系统位置」按钮打开的文件夹。</summary>
    [ObservableProperty]
    private string _systemLocationPath = string.Empty;

    /// <summary>窗口底色不透明度（40 ~ 100）。</summary>
    [ObservableProperty]
    private double _surfaceOpacityPercent;

    /// <summary>主题：0 跟随系统 / 1 深色 / 2 浅色。</summary>
    [ObservableProperty]
    private int _themeIndex;

    /// <summary>弹窗位置：0 左下 / 1 右下 / 2 左上 / 3 右上。</summary>
    [ObservableProperty]
    private int _popupPositionIndex;

    /// <summary>弹窗停留时长（秒）。</summary>
    [ObservableProperty]
    private double _popupDurationSeconds;

    /// <summary>纯色模式下不透明度固定，滑块禁用。</summary>
    [ObservableProperty]
    private bool _opacityEnabled;

    /// <summary>插入弹窗样式：0 卡片式 / 1 整窗式。</summary>
    [ObservableProperty]
    private int _toastStyleIndex;

    /// <summary>插入弹窗底色不透明度（40 ~ 100）。</summary>
    [ObservableProperty]
    private double _toastOpacityPercent;

    public string SurfaceOpacityText => $"{SurfaceOpacityPercent:0}%";

    public string ToastOpacityText => $"{ToastOpacityPercent:0}%";

    public string PopupDurationText => $"{PopupDurationSeconds:0} 秒";

    /// <summary>只有整窗式才需要选择系统背景；卡片式不套用系统材质。</summary>
    public bool ToastBackdropVisible => ToastStyleIndex == (int)ToastStyle.Window;

    /// <summary>整窗式 + 纯色时底色固定不透明，滑块禁用。</summary>
    public bool ToastOpacityEnabled =>
        !(ToastStyleIndex == (int)ToastStyle.Window
          && BackdropService.Capabilities.Resolve(SettingsStore.Current.ToastBackdrop) == BackdropKind.Solid);

    partial void OnSurfaceOpacityPercentChanged(double value)
    {
        OnPropertyChanged(nameof(SurfaceOpacityText));

        if (_synchronizing)
            return;

        SettingsStore.Current.SurfaceOpacity = Math.Clamp(value / 100.0, 0.4, 1.0);
        SettingsStore.NotifySurface();
    }

    partial void OnToastStyleIndexChanged(int value)
    {
        OnPropertyChanged(nameof(ToastBackdropVisible));
        OnPropertyChanged(nameof(ToastOpacityEnabled));

        if (_synchronizing || !Enum.IsDefined(typeof(ToastStyle), value))
            return;

        SettingsStore.Current.ToastStyle = (ToastStyle)value;
        SettingsStore.NotifyToast();
    }

    partial void OnToastOpacityPercentChanged(double value)
    {
        OnPropertyChanged(nameof(ToastOpacityText));

        if (_synchronizing)
            return;

        SettingsStore.Current.ToastOpacity = Math.Clamp(value / 100.0, 0.4, 1.0);
        SettingsStore.NotifyToast();
    }

    partial void OnThemeIndexChanged(int value)
    {
        if (_synchronizing || !Enum.IsDefined(typeof(AppTheme), value))
            return;

        SettingsStore.Current.Theme = (AppTheme)value;
        SettingsStore.NotifyAppearance();
    }

    partial void OnPopupPositionIndexChanged(int value)
    {
        if (_synchronizing || !Enum.IsDefined(typeof(PopupCorner), value))
            return;

        SettingsStore.Current.PopupPosition = (PopupCorner)value;
        SettingsStore.NotifyBehavior();
    }

    partial void OnPopupDurationSecondsChanged(double value)
    {
        OnPropertyChanged(nameof(PopupDurationText));

        if (_synchronizing)
            return;

        SettingsStore.Current.PopupDurationSeconds = Math.Clamp(value, 2, 30);
        SettingsStore.NotifyBehavior();
    }

    /// <summary>切换到「通用」分类。</summary>
    [RelayCommand]
    private void ShowGeneral() => SectionIndex = SectionGeneral;

    /// <summary>切换到「外观」分类。</summary>
    [RelayCommand]
    private void ShowAppearance() => SectionIndex = SectionAppearance;

    /// <summary>切换到「更新」分类。</summary>
    [RelayCommand]
    private void ShowUpdate() => SectionIndex = SectionUpdate;

    /// <summary>切换到「关于」分类。</summary>
    [RelayCommand]
    private void ShowAbout() => SectionIndex = SectionAbout;

    /// <summary>展开/收起「背景效果」选项列表。</summary>
    [RelayCommand]
    private void ToggleBackdropExpanded() => IsBackdropExpanded = !IsBackdropExpanded;

    /// <summary>恢复默认设置（背景回退为当前系统首选效果）。</summary>
    [RelayCommand]
    private void ResetDefaults()
    {
        var defaults = new AppSettings
        {
            Backdrop = BackdropService.Capabilities.PreferredDefault,
            ToastBackdrop = BackdropService.Capabilities.PreferredDefault,
            ShowMainWindowOnStartup = SettingsStore.Current.ShowMainWindowOnStartup,
            CheckUpdatesOnStartup = true,
            UpdateChannel = UpdateChannelPreference.Auto,
        };

        SettingsStore.Reset(defaults);

        _synchronizing = true;
        SystemLocationPath = defaults.SystemLocationPath;
        SurfaceOpacityPercent = Math.Round(defaults.SurfaceOpacity * 100);
        ShowToastOnArrival = defaults.ShowToastOnDriveArrival;
        PresenterToastEnabled = defaults.PresenterToastEnabled;
        AutoPlayOnDriveArrival = defaults.AutoPlayOnDriveArrival;
        ShowFileThumbnails = defaults.ShowFileThumbnails;
        OpenFoldersWithSingleClick = defaults.OpenFoldersWithSingleClick;
        VisualEffectsIndex = (int)defaults.VisualEffects;
        AutoPlayToastDurationSeconds = defaults.AutoPlayToastDurationSeconds;
        PresenterToastDurationSeconds = defaults.PresenterToastDurationSeconds;
        TrayClickIndex = (int)defaults.TrayClickAction;
        ToastStyleIndex = (int)defaults.ToastStyle;
        ToastOpacityPercent = Math.Round(defaults.ToastOpacity * 100);
        ThemeIndex = (int)defaults.Theme;
        PopupPositionIndex = (int)defaults.PopupPosition;
        PopupDurationSeconds = defaults.PopupDurationSeconds;
        WindowLevelIndex = (int)defaults.ToastWindowLevel;
        TopmostRefreshIndex = (int)defaults.TopmostRefreshMode;

        foreach (var option in BackdropOptions)
            option.IsSelected = option.Kind == defaults.Backdrop;

        foreach (var option in ToastBackdropOptions)
            option.IsSelected = option.Kind == defaults.ToastBackdrop;

        _synchronizing = false;
        UpdateOpacityAvailability();
        RefreshPresenterDevices();
        OnPropertyChanged(nameof(ToastOpacityEnabled));
        NotifyUiaState();
        Updates.ReloadFromSettings();

        SettingsStore.NotifyAppearance();
        SettingsStore.NotifySurface();
        SettingsStore.NotifyBehavior();
        SettingsStore.NotifyToast();
        SettingsStore.NotifyZOrder();
        SettingsStore.NotifyThumbnail();
        SettingsStore.NotifyVisualEffects();
    }

    private void SelectBackdrop(BackdropKind kind)
    {
        if (_synchronizing || !BackdropService.Capabilities.IsSupported(kind))
            return;

        SettingsStore.Current.Backdrop = kind;

        // 半透明模式没有系统材质兜底：底色接近不透明时看起来会和"纯色"一模一样。
        // 首次切换到该模式时给一个能透出桌面的浓度，之后仍可用滑块自由调整。
        if (kind == BackdropKind.Transparent && SettingsStore.Current.SurfaceOpacity > 0.6)
        {
            SettingsStore.Current.SurfaceOpacity = 0.55;
            SurfaceOpacityPercent = 55;
        }

        UpdateOpacityAvailability();
        SettingsStore.NotifyAppearance();
    }

    private void SyncSelection(BackdropKind kind)
    {
        _synchronizing = true;
        foreach (var option in BackdropOptions)
            option.IsSelected = option.Kind == kind;
        _synchronizing = false;
    }

    private void SelectToastBackdrop(BackdropKind kind)
    {
        if (_synchronizing || !BackdropService.Capabilities.IsSupported(kind))
            return;

        SettingsStore.Current.ToastBackdrop = kind;

        // 与主窗口一致：半透明且浓度过高时看起来会像纯色，先给一个能透出桌面的浓度
        if (kind == BackdropKind.Transparent && SettingsStore.Current.ToastOpacity > 0.6)
        {
            SettingsStore.Current.ToastOpacity = 0.55;
            ToastOpacityPercent = 55;
        }

        OnPropertyChanged(nameof(ToastOpacityEnabled));
        SettingsStore.NotifyToast();
    }

    private void SyncToastSelection(BackdropKind kind)
    {
        _synchronizing = true;
        foreach (var option in ToastBackdropOptions)
            option.IsSelected = option.Kind == kind;
        _synchronizing = false;
    }

    private void UpdateOpacityAvailability() =>
        OpacityEnabled = BackdropService.Capabilities.Resolve(SettingsStore.Current.Backdrop) != BackdropKind.Solid;
}
