using System;
using System.Collections.Generic;

namespace FluentUSB.Models;

/// <summary>弹窗停靠的屏幕角落。</summary>
public enum PopupCorner
{
    BottomLeft,
    BottomRight,
    TopLeft,
    TopRight,
}

/// <summary>窗口背景效果。</summary>
public enum BackdropKind
{
    /// <summary>不透明纯色，兼容性最好。</summary>
    Solid,

    /// <summary>半透明，无模糊。</summary>
    Transparent,

    /// <summary>Windows 模糊（Win10 1803+）。</summary>
    Blur,

    /// <summary>Windows 10 风格亚克力（Win10 1803+）。</summary>
    Acrylic10,

    /// <summary>Windows 11 系统亚克力（Win11 22H2+）。</summary>
    Acrylic11,

    /// <summary>Mica 云母（Windows 11）。</summary>
    Mica,

    /// <summary>Mica Alt 云母变体（Windows 11 22H2+）。</summary>
    MicaAlt,
}

/// <summary>主题偏好。</summary>
public enum AppTheme
{
    System,
    Dark,
    Light,
}

/// <summary>界面视觉效果档位（高光、阴影、发光与环境光等装饰效果）。</summary>
public enum VisualEffectsLevel
{
    /// <summary>关闭：只保留基础底色与文字。</summary>
    Off,

    /// <summary>轻量：高光描边、图标底色等纯绘制效果，无阴影与动效。</summary>
    Light,

    /// <summary>标准：加入悬停浮起、局部发光与轻量动效。</summary>
    Standard,

    /// <summary>华丽：环境光斑、跟随高光、玻璃卡片与完整动效。</summary>
    Deluxe,
}

/// <summary>单击托盘图标时执行的操作。</summary>
public enum TrayClickAction
{
    ShowMainWindow,
    OpenTrayMenu,
    OpenSettings,
    None,
}

/// <summary>插入弹窗的绘制方式。</summary>
public enum ToastStyle
{
    /// <summary>圆角卡片 + 自绘阴影，不套用系统材质。</summary>
    Card,

    /// <summary>窗口与卡片等大，套用系统材质与系统圆角，阴影由系统绘制。</summary>
    Window,
}

/// <summary>提示弹窗的窗口层级。</summary>
public enum ToastWindowLevel
{
    /// <summary>普通窗口层级，不强制置顶，会被其他窗口遮挡。</summary>
    NormalWindow,

    /// <summary>普通置顶（Topmost），可被其它置顶窗口盖住。</summary>
    Topmost,

    /// <summary>UIA 置顶：使用 UIA 令牌，显示在其它置顶窗口之上。</summary>
    UIAccess,
}

/// <summary>置顶保持（自动重新抢占层级）的触发方式。</summary>
public enum TopmostRefreshMode
{
    /// <summary>窗口层级变化时重新置顶（推荐）。</summary>
    OnZOrderChange,

    /// <summary>前台窗口变化时重新置顶。</summary>
    OnForegroundChange,

    /// <summary>每 200ms 重新置顶。</summary>
    Interval200ms,

    /// <summary>每 50ms 重新置顶（不推荐，开销较高）。</summary>
    Interval50ms,

    /// <summary>关闭，只按层级设置置顶一次。</summary>
    Off,
}

/// <summary>用户设置，持久化到 %AppData%\FluentUSB\settings.json。</summary>
public sealed class AppSettings
{
    /// <summary>窗口背景效果。</summary>
    public BackdropKind Backdrop { get; set; } = BackdropKind.Mica;

    /// <summary>窗口底色不透明度（0.4 ~ 1.0），纯色模式下固定为 1。</summary>
    public double SurfaceOpacity { get; set; } = 0.86;

    /// <summary>插入弹窗的绘制方式。</summary>
    public ToastStyle ToastStyle { get; set; } = ToastStyle.Card;

    /// <summary>插入弹窗的背景效果（仅整窗式生效）。</summary>
    public BackdropKind ToastBackdrop { get; set; } = BackdropKind.Mica;

    /// <summary>插入弹窗底色不透明度（0.4 ~ 1.0）。</summary>
    public double ToastOpacity { get; set; } = 0.86;

    /// <summary>主题偏好。</summary>
    public AppTheme Theme { get; set; } = AppTheme.System;

    /// <summary>界面视觉效果档位（高光、阴影、发光与环境光等装饰效果）。</summary>
    public VisualEffectsLevel VisualEffects { get; set; } = VisualEffectsLevel.Standard;

    /// <summary>插入弹窗停靠的角落。</summary>
    public PopupCorner PopupPosition { get; set; } = PopupCorner.BottomRight;

    /// <summary>弹窗与屏幕工作区边缘的距离（物理像素）。</summary>
    public int PopupMargin { get; set; } = 16;

    /// <summary>弹窗自动关闭时长（秒）；鼠标悬停时暂停倒计时。</summary>
    public double PopupDurationSeconds { get; set; } = 8;

    /// <summary>启动时是否显示主窗口；关闭时仅保留托盘图标。</summary>
    public bool ShowMainWindowOnStartup { get; set; }

    /// <summary>插入 U 盘时是否弹出提示卡片。</summary>
    public bool ShowToastOnDriveArrival { get; set; } = true;

    /// <summary>插入 U 盘时是否自动打开文件浏览器。</summary>
    public bool AutoPlayOnDriveArrival { get; set; }

    /// <summary>文件浏览器中为文件显示缩略图；无法提取时回退为图标。</summary>
    public bool ShowFileThumbnails { get; set; } = true;

    /// <summary>文件浏览器中单击文件夹直接进入；关闭时保持双击进入（默认）。</summary>
    public bool OpenFoldersWithSingleClick { get; set; }

    /// <summary>自动播放成功后的提示弹窗停留时长（秒）。</summary>
    public double AutoPlayToastDurationSeconds { get; set; } = 5;

    /// <summary>翻页笔提示弹窗的停留时长（秒）；鼠标悬停时暂停倒计时。</summary>
    public double PresenterToastDurationSeconds { get; set; } = 8;

    /// <summary>提示弹窗的窗口层级。</summary>
    public ToastWindowLevel ToastWindowLevel { get; set; } = ToastWindowLevel.NormalWindow;

    /// <summary>置顶保持（自动重新抢占层级）的触发方式。</summary>
    public TopmostRefreshMode TopmostRefreshMode { get; set; } = TopmostRefreshMode.OnZOrderChange;

    /// <summary>是否已经成功完成过 UIA 引导（准备失败或取消时保持为 false，便于重新引导）。</summary>
    public bool UiaAdminPrompted { get; set; }

    /// <summary>单击托盘图标时执行的操作（右键菜单不受影响）。</summary>
    public TrayClickAction TrayClickAction { get; set; } = TrayClickAction.ShowMainWindow;

    /// <summary>主窗口「打开系统位置」按钮打开的文件夹。</summary>
    public string SystemLocationPath { get; set; } =
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

    /// <summary>启动时自动检查更新，发现新版本时用提示弹窗通知。</summary>
    public bool CheckUpdatesOnStartup { get; set; } = true;

    /// <summary>更新频道偏好；Auto 表示跟随当前构建的频道。</summary>
    public UpdateChannelPreference UpdateChannel { get; set; } = UpdateChannelPreference.Auto;

    /// <summary>插入翻页笔时是否弹出提示；默认关闭，首次开启会引导录入键盘设备基线。</summary>
    public bool PresenterToastEnabled { get; set; }

    /// <summary>录入基线时已存在的键盘类设备标识（ContainerID）；之后只对不在基线里的新增设备提示。</summary>
    public List<string> PresenterBaseline { get; set; } = [];

    /// <summary>被用户标记为“普通键盘”的设备指纹列表。</summary>
    public List<string> PresenterIgnoreList { get; set; } = [];
}
