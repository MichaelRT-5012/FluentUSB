using System;
using Avalonia.Threading;
using Microsoft.Win32;

namespace FluentUSB.Services;

/// <summary>
/// 监视系统任务栏的明暗设置（个性化 → 系统模式），
/// 用于给 U 盘托盘图标切换白线/黑线版本。
/// 该设置没有可靠的后台变更通知，这里用低频轮询兜底。
/// </summary>
internal static class SystemThemeWatcher
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    private static DispatcherTimer? _timer;

    /// <summary>任务栏是否为浅色背景。</summary>
    public static bool IsLightTaskbar { get; private set; } = ReadIsLight();

    public static event Action? Changed;

    public static void Start()
    {
        if (_timer is not null)
            return;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();
    }

    private static void Refresh()
    {
        var isLight = ReadIsLight();
        if (isLight == IsLightTaskbar)
            return;

        IsLightTaskbar = isLight;
        Changed?.Invoke();
    }

    private static bool ReadIsLight()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey);
            return key?.GetValue("SystemUsesLightTheme") is not int value || value != 0;
        }
        catch (Exception ex)
        {
            Log.Error("读取系统任务栏主题失败", ex);
            return true;
        }
    }
}
