using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia.Threading;
using FluentUSB.Models;

namespace FluentUSB.Services;

/// <summary>
/// 设置的加载、保存与变更通知。
/// 变更分四类：外观（背景/主题，需要重设原生窗口效果）、底色浓度、弹窗位置/时长、插入弹窗外观。
/// 写入带 400ms 防抖，避免拖动滑块时频繁写盘。
/// </summary>
internal static class SettingsStore
{
    private static readonly string SettingsDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FluentUSB");

    private static readonly string FilePath = Path.Combine(SettingsDirectory, "settings.json");

    /// <summary>设置文件位置（设置页「关于」中展示）。</summary>
    public static string SettingsFilePath => FilePath;

    private static DispatcherTimer? _saveTimer;

    private static bool _loaded;

    public static AppSettings Current { get; private set; } = new();

    /// <summary>本次启动前设置文件是否已存在（用于判断是否为全新安装）。</summary>
    public static bool LoadedFromDisk { get; private set; }

    /// <summary>背景效果或主题发生变化（需要重新应用原生窗口效果）。</summary>
    public static event Action? AppearanceChanged;

    /// <summary>只有窗口底色浓度变化（不需要重设原生效果）。</summary>
    public static event Action? SurfaceChanged;

    /// <summary>弹窗位置/时长变化。</summary>
    public static event Action? BehaviorChanged;

    /// <summary>插入弹窗外观（样式/背景/浓度）变化。</summary>
    public static event Action? ToastChanged;

    /// <summary>提示弹窗的窗口层级或置顶保持方式变化。</summary>
    public static event Action? ZOrderChanged;

    /// <summary>文件浏览器是否显示缩略图变化。</summary>
    public static event Action? ThumbnailChanged;

    /// <summary>界面视觉效果档位变化（高光/阴影/发光/环境光等）。</summary>
    public static event Action? VisualEffectsChanged;

    public static void Load()
    {
        if (_loaded)
            return;

        _loaded = true;

        try
        {
            LoadedFromDisk = File.Exists(FilePath);
            if (LoadedFromDisk)
            {
                var json = File.ReadAllText(FilePath);
                Current = Sanitize(
                    JsonSerializer.Deserialize(json, SettingsJsonContext.Default.AppSettings) ?? new AppSettings());
            }

            Log.Info($"设置已加载：背景={Current.Backdrop}，主题={Current.Theme}");
        }
        catch (Exception ex)
        {
            Log.Error("加载设置失败，使用默认值", ex);
            Current = new AppSettings();
        }
    }

    /// <summary>用给定设置替换当前设置并立即落盘（用于恢复默认）。</summary>
    public static void Reset(AppSettings settings)
    {
        Current = Sanitize(settings);
        SaveNow();
    }

    public static void NotifyAppearance()
    {
        ScheduleSave();
        AppearanceChanged?.Invoke();
    }

    public static void NotifySurface()
    {
        ScheduleSave();
        SurfaceChanged?.Invoke();
    }

    public static void NotifyBehavior()
    {
        ScheduleSave();
        BehaviorChanged?.Invoke();
    }

    public static void NotifyToast()
    {
        ScheduleSave();
        ToastChanged?.Invoke();
    }

    public static void NotifyZOrder()
    {
        ScheduleSave();
        ZOrderChanged?.Invoke();
    }

    public static void NotifyThumbnail()
    {
        ScheduleSave();
        ThumbnailChanged?.Invoke();
    }

    public static void NotifyVisualEffects()
    {
        ScheduleSave();
        VisualEffectsChanged?.Invoke();
    }

    /// <summary>不影响当前界面的偏好项（如启动行为），只需落盘。</summary>
    public static void NotifyGeneral() => ScheduleSave();

    /// <summary>立即写入磁盘（防抖定时器会先取消）。</summary>
    public static void SaveNow()
    {
        _saveTimer?.Stop();

        try
        {
            Directory.CreateDirectory(SettingsDirectory);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(Current, SettingsJsonContext.Default.AppSettings));
        }
        catch (Exception ex)
        {
            Log.Error("保存设置失败", ex);
        }
    }

    public static AppSettings Sanitize(AppSettings settings)
    {
        if (!Enum.IsDefined(settings.Backdrop))
            settings.Backdrop = BackdropKind.Solid;

        if (!Enum.IsDefined(settings.ToastBackdrop))
            settings.ToastBackdrop = BackdropKind.Mica;

        if (!Enum.IsDefined(settings.ToastStyle))
            settings.ToastStyle = ToastStyle.Card;

        if (!Enum.IsDefined(settings.Theme))
            settings.Theme = AppTheme.System;

        if (!Enum.IsDefined(settings.VisualEffects))
            settings.VisualEffects = VisualEffectsLevel.Standard;

        if (!Enum.IsDefined(settings.PopupPosition))
            settings.PopupPosition = PopupCorner.BottomRight;

        if (!Enum.IsDefined(settings.TrayClickAction))
            settings.TrayClickAction = TrayClickAction.ShowMainWindow;

        if (!Enum.IsDefined(settings.UpdateChannel))
            settings.UpdateChannel = UpdateChannelPreference.Auto;

        if (!Enum.IsDefined(settings.ToastWindowLevel))
            settings.ToastWindowLevel = ToastWindowLevel.NormalWindow;

        if (!Enum.IsDefined(settings.TopmostRefreshMode))
            settings.TopmostRefreshMode = TopmostRefreshMode.OnZOrderChange;

        settings.SurfaceOpacity = Math.Clamp(settings.SurfaceOpacity, 0.4, 1.0);
        settings.ToastOpacity = Math.Clamp(settings.ToastOpacity, 0.4, 1.0);
        settings.PopupMargin = Math.Clamp(settings.PopupMargin, 4, 64);

        // 与设置页滑块的取值范围保持一致（2 ~ 30 秒）
        settings.PopupDurationSeconds = Math.Clamp(settings.PopupDurationSeconds, 2, 30);
        // 自动播放成功提示的停留时长（1 ~ 10 秒）
        settings.AutoPlayToastDurationSeconds = Math.Clamp(settings.AutoPlayToastDurationSeconds, 1, 10);
        // 翻页笔提示的停留时长（2 ~ 30 秒）
        settings.PresenterToastDurationSeconds = Math.Clamp(settings.PresenterToastDurationSeconds, 2, 30);

        if (string.IsNullOrWhiteSpace(settings.SystemLocationPath))
            settings.SystemLocationPath = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

        settings.PresenterBaseline = (settings.PresenterBaseline ?? [])
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        settings.PresenterIgnoreList = (settings.PresenterIgnoreList ?? [])
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return settings;
    }

    private static void ScheduleSave()
    {
        if (_saveTimer is null)
        {
            _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            _saveTimer.Tick += (_, _) =>
            {
                _saveTimer?.Stop();
                SaveNow();
            };
        }

        _saveTimer.Stop();
        _saveTimer.Start();
    }
}

/// <summary>
/// 设置文件的 JSON 源生成上下文：序列化走编译期生成的代码，
/// 不依赖反射，冷启动更快，也便于后续启用裁剪或 Native AOT。
/// </summary>
[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class SettingsJsonContext : JsonSerializerContext
{
}
