using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using FluentUSB.Models;
using FluentUSB.Services;
using FluentUSB.ViewModels;

namespace FluentUSB.Views;

/// <summary>
/// 启动自动检查发现新版本时的提示浮窗。
/// 点击打开设置页「更新」分类；倒计时结束自动关闭（悬停暂停）。
/// </summary>
public partial class UpdateToastWindow : Window, IAppearanceHost
{
    private readonly TimeSpan _duration;
    private readonly DispatcherTimer _countdownTimer;
    private readonly ToastZOrderKeeper _zOrderKeeper;
    private readonly ScaleTransform _countdownTransform;
    private readonly Stopwatch _clock = new();
    private TimeSpan _remaining;
    private TimeSpan _lastTick;
    private bool _paused;
    private bool _dismissed;

    /// <summary>仅供设计器预览使用；运行时请使用带 release 参数的构造函数。</summary>
    public UpdateToastWindow()
        : this(new ReleaseInfo
        {
            Tag = "v0.2.0",
            DisplayVersion = "0.2.0",
            Channel = ReleaseChannel.Stable,
            PublishedAt = DateTimeOffset.Now,
        })
    {
    }

    public UpdateToastWindow(ReleaseInfo release)
    {
        InitializeComponent();

        _zOrderKeeper = new ToastZOrderKeeper(this);

        // 卡片底色由 BackdropService 统一管理，避免主题切换时被主题资源覆盖
        BackdropService.ApplySurface(this);
        VisualEffectsService.Attach(this);

        HeadlineText.Text = $"发现新版本 {release.DisplayVersion}";
        DetailText.Text = $"{UpdateService.CurrentBuild.DisplayVersion} → {release.DisplayVersion} · {release.ChannelText}";

        _duration = TimeSpan.FromSeconds(Math.Max(4, SettingsStore.Current.PopupDurationSeconds));
        _remaining = _duration;

        // 倒计时填充条用缩放变换，不触发布局重排（与插入提示窗一致）
        _countdownTransform = new ScaleTransform(1, 1);
        CountdownFill.RenderTransform = _countdownTransform;
        CountdownFill.RenderTransformOrigin = new RelativePoint(0, 0.5, RelativeUnit.Relative);

        // 约 20fps 刷新倒计时条，与插入提示窗保持一致
        _countdownTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _countdownTimer.Tick += OnCountdownTick;

        Opened += OnWindowOpened;
        Closed += (_, _) => _countdownTimer.Stop();
        ActualThemeVariantChanged += (_, _) => BackdropService.Apply(this);
        PointerPressed += OnToastPointerPressed;
        PointerEntered += (_, _) => _paused = true;
        PointerExited += (_, _) => _paused = false;
    }

    public Border? SurfaceHost => RootCard;

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        BackdropService.Apply(this);

        if (TryGetPlatformHandle() is { } handle && handle.Handle != IntPtr.Zero)
            BackdropNative.SetRoundedCorners(handle.Handle, true);

        PositionOnScreen();

        // 延后一帧进入 Show 状态，触发淡入
        Dispatcher.UIThread.Post(() => RootCard.Classes.Add("Show"), DispatcherPriority.Render);

        _clock.Restart();
        _lastTick = TimeSpan.Zero;
        _countdownTimer.Start();
    }

    /// <summary>按「插入弹窗」的停靠角落把提示放到鼠标所在屏幕。</summary>
    private void PositionOnScreen()
    {
        var screen = FindTargetScreen();
        if (screen is null)
            return;

        var area = screen.WorkingArea;
        var scale = screen.Scaling;
        var width = (int)(Width * scale);
        var height = (int)(Height * scale);

        var settings = SettingsStore.Current;
        var margin = settings.PopupMargin;

        var left = settings.PopupPosition is PopupCorner.BottomLeft or PopupCorner.TopLeft;
        var bottom = settings.PopupPosition is PopupCorner.BottomLeft or PopupCorner.BottomRight;

        Position = new PixelPoint(
            left ? area.X + margin : area.Right - width - margin,
            bottom ? area.Bottom - height - margin : area.Y + margin);
    }

    private Screen? FindTargetScreen()
    {
        if (TryGetCursorPosition(out var point))
        {
            try
            {
                var screen = Screens.ScreenFromPoint(point);
                if (screen is not null)
                    return screen;
            }
            catch (Exception)
            {
                // 坐标不在任何屏幕内时回退主屏
            }
        }

        return Screens.Primary ?? (Screens.All.Count > 0 ? Screens.All[0] : null);
    }

    private void OnCountdownTick(object? sender, EventArgs e)
    {
        var now = _clock.Elapsed;
        var elapsed = now - _lastTick;
        _lastTick = now;

        if (_paused)
            return;

        _remaining -= elapsed;
        var ratio = _duration.TotalMilliseconds <= 0
            ? 0
            : Math.Clamp(_remaining.TotalMilliseconds / _duration.TotalMilliseconds, 0, 1);
        _countdownTransform.ScaleX = ratio;

        if (_remaining <= TimeSpan.Zero)
            Dismiss();
    }

    // 左键点击提示 → 打开设置页「更新」分类
    private void OnToastPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        (Application.Current as App)?.OpenSettings(SettingsViewModel.SectionUpdate);
        Dismiss();
    }

    private void OnCloseButtonPointerPressed(object? sender, PointerPressedEventArgs e) => e.Handled = true;

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Dismiss();

    /// <summary>播放退场动画后关闭窗口（可重复调用）。</summary>
    public void Dismiss()
    {
        if (_dismissed)
            return;

        _dismissed = true;
        _countdownTimer.Stop();
        RootCard.Classes.Remove("Show");
        DispatcherTimer.RunOnce(Close, TimeSpan.FromMilliseconds(220));
    }

    private static bool TryGetCursorPosition(out PixelPoint point)
    {
        if (GetCursorPos(out var native))
        {
            point = new PixelPoint(native.X, native.Y);
            return true;
        }

        point = default;
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);
}
