using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using FluentUSB.Models;
using FluentUSB.Services;

namespace FluentUSB.ViewModels;

/// <summary>初次引导里的一个简化背景选项（同组效果合并为一项目）。</summary>
public sealed class OobeBackdropOption : ObservableObject
{
    private readonly BackdropKind[] _kinds;
    private readonly Action<BackdropKind> _select;
    private bool _isSelected;

    public OobeBackdropOption(string title, BackdropKind[] kinds, Action<BackdropKind> select)
    {
        Title = title;
        _kinds = kinds;
        _select = select;
    }

    public string Title { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (!SetProperty(ref _isSelected, value) || !value)
                return;

            _select(FirstSupported());
        }
    }

    /// <summary>按当前配置回显选中状态（不触发写设置）。</summary>
    public void SetSelected(bool selected) => SetProperty(ref _isSelected, selected, nameof(IsSelected));

    private BackdropKind FirstSupported() =>
        _kinds.FirstOrDefault(BackdropService.Capabilities.IsSupported, BackdropKind.Solid);
}

/// <summary>引导底部的进度圆点。</summary>
public sealed partial class OobeStepDot : ObservableObject
{
    [ObservableProperty]
    private bool _isActive;
}

/// <summary>
/// 初次启动引导（OOBE）：四步向导，修改即时生效并持久化。
/// </summary>
public partial class OobeViewModel : ObservableObject
{
    private const int LastStep = 3;

    private bool _synchronizing;

    /// <summary>开启翻页笔提示时请求弹窗录入设备基线（由窗口提供模态对话框）。</summary>
    public Func<Task<bool>>? BaselineRequested;

    public OobeViewModel()
    {
        var settings = SettingsStore.Current;

        _startWithWindows = StartupService.IsEnabled;
        _showMainWindowOnStartup = settings.ShowMainWindowOnStartup;
        _showToastOnArrival = settings.ShowToastOnDriveArrival;
        _presenterToastEnabled = settings.PresenterToastEnabled;
        _themeIndex = (int)settings.Theme;
        _toastStyleIndex = (int)settings.ToastStyle;
        _popupPositionIndex = (int)settings.PopupPosition;

        BuildBackdropOptions(settings.Backdrop);

        for (var i = 0; i <= LastStep; i++)
            StepDots.Add(new OobeStepDot());

        UpdateStepState();
    }

    /// <summary>简化后的背景选项（不支持的项直接不出现）。</summary>
    public ObservableCollection<OobeBackdropOption> BackdropOptions { get; } = [];

    public ObservableCollection<OobeStepDot> StepDots { get; } = [];

    /// <summary>当前步骤：0 欢迎 / 1 启动 / 2 外观 / 3 插入弹窗。</summary>
    [ObservableProperty]
    private int _stepIndex;

    [ObservableProperty]
    private bool _startWithWindows;

    [ObservableProperty]
    private bool _showMainWindowOnStartup;

    [ObservableProperty]
    private bool _showToastOnArrival;

    /// <summary>插入翻页笔时是否提示；默认关闭，首次开启会引导录入键盘基线。</summary>
    [ObservableProperty]
    private bool _presenterToastEnabled;

    /// <summary>主题：0 跟随系统 / 1 深色 / 2 浅色。</summary>
    [ObservableProperty]
    private int _themeIndex;

    /// <summary>插入弹窗样式：0 卡片式 / 1 整窗式。</summary>
    [ObservableProperty]
    private int _toastStyleIndex;

    /// <summary>弹窗位置：0 左下 / 1 右下 / 2 左上 / 3 右上。</summary>
    [ObservableProperty]
    private int _popupPositionIndex;

    public bool IsLastStep => StepIndex >= LastStep;

    /// <summary>欢迎页只有中间的圆形箭头按钮，不显示底部导航。</summary>
    public bool NavVisible => StepIndex > 0;

    public string NextText => IsLastStep ? "完成" : "下一步";

    public string StepTitle => StepIndex switch
    {
        0 => "欢迎使用 FluentUSB",
        1 => "启动设置",
        2 => "外观与主题",
        _ => "插入弹窗",
    };

    public string StepDescription => StepIndex switch
    {
        0 => "几个简单设置，之后随时可以在设置中修改",
        1 => "决定 FluentUSB 如何随系统启动",
        2 => "选择喜欢的窗口观感",
        _ => "设置插入 U 盘与翻页笔时的提示方式",
    };

    public void GoNext()
    {
        if (StepIndex < LastStep)
            StepIndex++;
    }

    public void GoBack()
    {
        if (StepIndex > 0)
            StepIndex--;
    }

    partial void OnStepIndexChanged(int value) => UpdateStepState();

    private void UpdateStepState()
    {
        for (var i = 0; i < StepDots.Count; i++)
            StepDots[i].IsActive = i == StepIndex;

        OnPropertyChanged(nameof(IsLastStep));
        OnPropertyChanged(nameof(NavVisible));
        OnPropertyChanged(nameof(NextText));
        OnPropertyChanged(nameof(StepTitle));
        OnPropertyChanged(nameof(StepDescription));
    }

    private void BuildBackdropOptions(BackdropKind current)
    {
        // 与设置页的七种效果相比，引导只保留四类直观选择；同组取第一个受支持的效果
        var groups = new (string Title, BackdropKind[] Kinds)[]
        {
            ("纯色", [BackdropKind.Solid]),
            ("半透明", [BackdropKind.Transparent]),
            ("模糊", [BackdropKind.Blur]),
            ("云母", [BackdropKind.Mica, BackdropKind.MicaAlt]),
            ("亚克力", [BackdropKind.Acrylic11, BackdropKind.Acrylic10]),
        };

        foreach (var (title, kinds) in groups)
        {
            if (!kinds.Any(BackdropService.Capabilities.IsSupported))
                continue;

            var option = new OobeBackdropOption(title, kinds, SelectBackdrop);
            option.SetSelected(kinds.Contains(current));
            BackdropOptions.Add(option);
        }

        if (BackdropOptions.Count > 0 && !BackdropOptions.Any(o => o.IsSelected))
            BackdropOptions[0].SetSelected(true);
    }

    private void SelectBackdrop(BackdropKind kind)
    {
        if (_synchronizing || !BackdropService.Capabilities.IsSupported(kind))
            return;

        SettingsStore.Current.Backdrop = kind;
        SettingsStore.NotifyAppearance();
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

    partial void OnShowToastOnArrivalChanged(bool value)
    {
        if (_synchronizing)
            return;

        SettingsStore.Current.ShowToastOnDriveArrival = value;
        SettingsStore.NotifyToast();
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
    }

    partial void OnThemeIndexChanged(int value)
    {
        if (_synchronizing || !Enum.IsDefined(typeof(AppTheme), value))
            return;

        SettingsStore.Current.Theme = (AppTheme)value;
        SettingsStore.NotifyAppearance();
    }

    partial void OnToastStyleIndexChanged(int value)
    {
        if (_synchronizing || !Enum.IsDefined(typeof(ToastStyle), value))
            return;

        SettingsStore.Current.ToastStyle = (ToastStyle)value;
        SettingsStore.NotifyToast();
    }

    partial void OnPopupPositionIndexChanged(int value)
    {
        if (_synchronizing || !Enum.IsDefined(typeof(PopupCorner), value))
            return;

        SettingsStore.Current.PopupPosition = (PopupCorner)value;
        SettingsStore.NotifyBehavior();
    }
}
