using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using FluentUSB.Models;
using FluentUSB.Services;

namespace FluentUSB.Views;

/// <summary>翻页笔提示窗上的快捷操作。</summary>
public enum PresenterToastAction
{
    OpenPowerPoint,
    ShowDetails,
    CorrectNotPresenter,
    IgnoreDevice,
}

/// <summary>
/// 识别到新增翻页笔/键盘设备时的提示浮窗。
/// 外观（卡片/整窗、背景、浓度、主题、停靠位置、停留时长）与插入 U 盘弹窗共用设置；
/// 主操作是打开 PowerPoint，其余操作收在「更多」菜单里，保持布局简洁。
/// </summary>
public partial class PresenterToastWindow : Window, IAppearanceHost
{
    private const uint SpiGetClientAreaAnimation = 0x1042;

    private readonly DispatcherTimer _countdownTimer;
    private readonly DispatcherTimer _moveTimer;
    private readonly ToastZOrderKeeper _zOrderKeeper;
    private readonly TimeSpan _duration;
    private readonly bool _animationsEnabled;
    private readonly Stopwatch _clock = new();
    private readonly Stopwatch _moveClock = new();
    private readonly ScaleTransform _countdownTransform;
    private readonly Action<PresenterToastAction>? _onAction;
    private TimeSpan _remaining;
    private TimeSpan _lastTick;
    private PixelPoint _currentPosition;
    private PixelPoint _moveFrom;
    private PixelPoint _moveTo;
    private TimeSpan _moveDuration;
    private bool _paused;
    private bool _dismissed;

    /// <summary>仅供设计器预览使用。</summary>
    public PresenterToastWindow()
        : this(new PresenterDeviceInfo
        {
            Fingerprint = "preview",
            DisplayName = "示例翻页笔",
            Manufacturer = "示例厂商",
            VendorId = 0x1234,
            ProductId = 0x5678,
            ContainerId = "preview",
            UsagesSummary = "PageUp、PageDown、Esc",
            InterfacePath = @"\\?\HID#VID_1234&PID_5678",
        }, null)
    {
    }

    public PresenterToastWindow(PresenterDeviceInfo device, Action<PresenterToastAction>? onAction)
    {
        InitializeComponent();

        _zOrderKeeper = new ToastZOrderKeeper(this);

        BackdropService.ApplySurface(this);
        VisualEffectsService.Attach(this);
        _onAction = onAction;
        _animationsEnabled = SystemAnimationsEnabled();

        DeviceNameText.Text = device.DisplayName;
        ToolTip.SetTip(DeviceNameText, device.DisplayName);

        _duration = TimeSpan.FromSeconds(SettingsStore.Current.PresenterToastDurationSeconds);
        _remaining = _duration;

        _countdownTransform = new ScaleTransform(1, 1);
        CountdownFill.RenderTransform = _countdownTransform;
        CountdownFill.RenderTransformOrigin = new RelativePoint(0, 0.5, RelativeUnit.Relative);

        _countdownTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _countdownTimer.Tick += OnCountdownTick;

        _moveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _moveTimer.Tick += OnMoveTick;

        Opened += OnWindowOpened;
        Closed += (_, _) =>
        {
            _countdownTimer.Stop();
            _moveTimer.Stop();
            SettingsStore.ToastChanged -= OnToastAppearanceChanged;
            SettingsStore.BehaviorChanged -= OnBehaviorChanged;
        };
        SettingsStore.ToastChanged += OnToastAppearanceChanged;
        SettingsStore.BehaviorChanged += OnBehaviorChanged;
        ActualThemeVariantChanged += (_, _) => ApplyToastAppearance();
        PointerEntered += (_, _) => _paused = true;
        PointerExited += (_, _) => _paused = false;
    }

    public Border? SurfaceHost => RootCard;

    public bool UsesToastAppearance => true;

    private void OnToastAppearanceChanged() => ApplyToastAppearance();

    private void OnBehaviorChanged()
    {
        if (IsVisible)
            PositionOnScreen();
    }

    /// <summary>与 U 盘插入弹窗共用「插入弹窗外观」设置，切换卡片式/整窗式时即时刷新。</summary>
    public void ApplyToastAppearance()
    {
        var windowStyle = SettingsStore.Current.ToastStyle == ToastStyle.Window;

        if (windowStyle)
        {
            Width = 344;
            Height = 120;
            RootCard.Margin = default;
            RootCard.CornerRadius = default;
            RootCard.BorderThickness = default;
            RootCard.BoxShadow = default;
        }
        else
        {
            Width = 360;
            Height = 136;
            RootCard.Margin = new Thickness(8);
            RootCard.CornerRadius = new CornerRadius(8);
            RootCard.BorderThickness = new Thickness(1);
            RootCard.BoxShadow = BoxShadows.Parse("0 8 24 -8 #66000000");
        }

        RootCard.Classes.Set("Static", windowStyle);

        if (TryGetPlatformHandle() is { } handle && handle.Handle != IntPtr.Zero)
            BackdropNative.SetRoundedCorners(handle.Handle, windowStyle);

        BackdropService.Apply(this);

        if (IsVisible)
            PositionOnScreen();
    }

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        ApplyToastAppearance();

        if (TryComputeTargetPosition(out var target, out var scale))
        {
            if (_animationsEnabled)
            {
                var slide = (int)(Width * scale);
                SetPosition(new PixelPoint(target.X - slide, target.Y));
                AnimatePositionTo(target, TimeSpan.FromMilliseconds(520));
            }
            else
            {
                SetPosition(target);
            }
        }

        if (_animationsEnabled)
        {
            Dispatcher.UIThread.Post(() => RootCard.Classes.Add("Show"), DispatcherPriority.Render);
        }
        else
        {
            RootCard.Transitions = null;
            RootCard.Classes.Add("Show");
        }

        _clock.Restart();
        _lastTick = TimeSpan.Zero;
        _countdownTimer.Start();
    }

    private void PositionOnScreen(bool animate = false)
    {
        if (!TryComputeTargetPosition(out var target, out _))
            return;

        if (!animate || !_animationsEnabled)
        {
            StopMoveAnimation();
            SetPosition(target);
            return;
        }

        AnimatePositionTo(target, TimeSpan.FromMilliseconds(280));
    }

    private bool TryComputeTargetPosition(out PixelPoint target, out double scale)
    {
        target = default;
        scale = 1;

        var screen = FindTargetScreen();
        if (screen is null)
            return false;

        var area = screen.WorkingArea;
        scale = screen.Scaling <= 0 ? 1 : screen.Scaling;
        var width = (int)(Width * scale);
        var height = (int)(Height * scale);

        var settings = SettingsStore.Current;
        var margin = settings.PopupMargin;

        var left = settings.PopupPosition is PopupCorner.BottomLeft or PopupCorner.TopLeft;
        var bottom = settings.PopupPosition is PopupCorner.BottomLeft or PopupCorner.BottomRight;

        target = new PixelPoint(
            left ? area.X + margin : area.Right - width - margin,
            bottom ? area.Bottom - height - margin : area.Y + margin);
        return true;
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

    private void SetPosition(PixelPoint position)
    {
        _currentPosition = position;
        Position = position;
    }

    private void AnimatePositionTo(PixelPoint target, TimeSpan duration)
    {
        StopMoveAnimation();

        _moveFrom = _currentPosition;
        _moveTo = target;
        if (_moveFrom == _moveTo)
        {
            SetPosition(target);
            return;
        }

        _moveDuration = duration;
        _moveClock.Restart();
        _moveTimer.Start();
    }

    private void OnMoveTick(object? sender, EventArgs e)
    {
        var total = _moveDuration.TotalMilliseconds;
        if (total <= 0)
        {
            StopMoveAnimation();
            SetPosition(_moveTo);
            return;
        }

        var t = Math.Clamp(_moveClock.Elapsed.TotalMilliseconds / total, 0, 1);
        var eased = 1 - Math.Pow(1 - t, 3);
        var x = _moveFrom.X + (int)Math.Round((_moveTo.X - _moveFrom.X) * eased);
        var y = _moveFrom.Y + (int)Math.Round((_moveTo.Y - _moveFrom.Y) * eased);
        SetPosition(new PixelPoint(x, y));

        if (t >= 1)
        {
            StopMoveAnimation();
            SetPosition(_moveTo);
        }
    }

    private void StopMoveAnimation()
    {
        _moveTimer.Stop();
        _moveClock.Stop();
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

    private void OnOpenPowerPointClick(object? sender, RoutedEventArgs e) => Invoke(PresenterToastAction.OpenPowerPoint);

    private void OnShowDetailsClick(object? sender, RoutedEventArgs e) => Invoke(PresenterToastAction.ShowDetails);

    private void OnCorrectClick(object? sender, RoutedEventArgs e) => Invoke(PresenterToastAction.CorrectNotPresenter);

    private void OnIgnoreClick(object? sender, RoutedEventArgs e) => Invoke(PresenterToastAction.IgnoreDevice);

    private void Invoke(PresenterToastAction action)
    {
        _onAction?.Invoke(action);
        Dismiss();
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Dismiss();

    /// <summary>播放退场动画后关闭窗口（可重复调用）。</summary>
    public void Dismiss()
    {
        if (_dismissed)
            return;

        _dismissed = true;
        _countdownTimer.Stop();
        StopMoveAnimation();
        RootCard.Classes.Remove("Show");

        if (_animationsEnabled)
            DispatcherTimer.RunOnce(Close, TimeSpan.FromMilliseconds(240));
        else
            Close();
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

    private static bool SystemAnimationsEnabled()
    {
        try
        {
            return !SystemParametersInfo(SpiGetClientAreaAnimation, 0, out var enabled, 0) || enabled != 0;
        }
        catch (Exception)
        {
            return true;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, out int pvParam, uint fWinIni);
}
