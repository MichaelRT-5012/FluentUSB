using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Platform;
using Avalonia.Threading;
using FluentUSB.Models;
using FluentUSB.Services;
using FluentUSB.ViewModels;

namespace FluentUSB.Views;

/// <summary>
/// U 盘插入提示弹窗：展示盘名/盘符/容量，点击一键打开。
/// 倒计时结束自动关闭（鼠标悬停暂停倒计时）；
/// 弹出位置与停留时长由设置页控制（默认屏幕右下角、8 秒）。
/// </summary>
public partial class UsbToastWindow : Window, IAppearanceHost
{
    private const uint SpiGetClientAreaAnimation = 0x1042;

    private readonly DispatcherTimer _countdownTimer;
    private readonly DispatcherTimer _moveTimer;
    private readonly ToastZOrderKeeper _zOrderKeeper;
    private readonly TimeSpan _duration;
    private readonly bool _preview;
    private readonly bool _animationsEnabled;
    private readonly Stopwatch _clock = new();
    private readonly Stopwatch _moveClock = new();
    private readonly ScaleTransform _countdownTransform;
    private TimeSpan _remaining;
    private TimeSpan _lastTick;
    private PixelPoint _currentPosition;
    private PixelPoint _moveFrom;
    private PixelPoint _moveTo;
    private TimeSpan _moveDuration;
    private bool _paused;
    private bool _dismissed;

    /// <summary>仅供设计器预览使用；运行时请使用带 drive 参数的构造函数。</summary>
    public UsbToastWindow()
        : this(new UsbDriveInfo("D:", @"D:\", "示例 U 盘", "exFAT", 15_902_400_000, 3_412_000_000))
    {
    }

    /// <param name="preview">设置页的预览窗：只展示外观，点击时不打开示例盘符。</param>
    /// <param name="autoOpened">自动播放已成功打开 U 盘：切换为“已自动打开”状态并使用较短停留时长。</param>
    public UsbToastWindow(UsbDriveInfo drive, bool preview = false, bool autoOpened = false)
    {
        InitializeComponent();

        _zOrderKeeper = new ToastZOrderKeeper(this);

        // 卡片底色由 BackdropService 统一管理，避免主题切换时被主题资源覆盖
        BackdropService.ApplySurface(this);
        VisualEffectsService.Attach(this);

        DataContext = new UsbDriveViewModel(drive);
        DriveLetter = drive.DriveLetter;
        _preview = preview;
        _animationsEnabled = SystemAnimationsEnabled();

        var settings = SettingsStore.Current;
        var durationSeconds = autoOpened
            ? Math.Clamp(settings.AutoPlayToastDurationSeconds, 1, 10)
            : settings.PopupDurationSeconds;
        _duration = TimeSpan.FromSeconds(durationSeconds);
        _remaining = _duration;

        // 倒计时填充条用缩放变换，不触发布局重排
        _countdownTransform = new ScaleTransform(1, 1);
        CountdownFill.RenderTransform = _countdownTransform;
        CountdownFill.RenderTransformOrigin = new RelativePoint(0, 0.5, RelativeUnit.Relative);

        if (autoOpened)
            ConfigureAutoOpenedState();

        // 约 20fps 刷新倒计时条：既看不出台阶感，又减少界面线程唤醒
        _countdownTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _countdownTimer.Tick += OnCountdownTick;

        // 窗口位置动画：滑入与堆叠避让都用它，按真实时间推进
        _moveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _moveTimer.Tick += OnMoveTick;

        Opened += OnWindowOpened;
        Closed += (_, _) =>
        {
            _countdownTimer.Stop();
            _moveTimer.Stop();
            SettingsStore.ToastChanged -= OnToastAppearanceChanged;
        };
        SettingsStore.ToastChanged += OnToastAppearanceChanged;
        ActualThemeVariantChanged += (_, _) => ApplyToastAppearance();
        PointerPressed += OnToastPointerPressed;
        PointerEntered += (_, _) => _paused = true;
        PointerExited += (_, _) => _paused = false;
    }

    public Border? SurfaceHost => RootCard;

    public bool UsesToastAppearance => true;

    /// <summary>自动播放成功后的弹窗：勾选图标、文案与更轻快的进度条。</summary>
    private void ConfigureAutoOpenedState()
    {
        RootCard.Classes.Add("Success");

        UsbGlyph.IsVisible = false;
        CheckGlyph.IsVisible = true;
        SuccessRing.IsVisible = true;
        ChevronIcon.IsVisible = false;

        HintText.Text = "已自动打开";
        HintText.Classes.Add("Success");

        // 成功提示的倒计时条稍粗一些，并用强调色渐变，让完成感更明显
        CountdownTrack.Height = 4;
        CountdownFill.CornerRadius = new CornerRadius(2);
        CountdownFill.Background = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.Parse("#1E90FF"), 0),
                new GradientStop(Color.Parse("#8CC8FF"), 1),
            },
        };
    }

    // 弹窗打开期间改「插入弹窗外观」，让当前弹窗即时刷新（设置页的「预览」也靠它）
    private void OnToastAppearanceChanged() => ApplyToastAppearance();

    /// <summary>
    /// 按「插入弹窗外观」设置调整卡片形态并重新应用背景：
    /// 卡片式 = 圆角卡片 + 自绘阴影；整窗式 = 窗口与卡片等大，交给系统材质与圆角。
    /// </summary>
    public void ApplyToastAppearance()
    {
        var windowStyle = SettingsStore.Current.ToastStyle == ToastStyle.Window;

        if (windowStyle)
        {
            // 整窗式没有余量画自绘阴影，边框也交给系统材质；
            // 窗口缩到与卡片式可见区域等大，避免整窗式显得比卡片式大一圈
            Width = 344;
            Height = 92;
            RootCard.Margin = default;
            RootCard.CornerRadius = default;
            RootCard.BorderThickness = default;
            RootCard.BoxShadow = default;
        }
        else
        {
            Width = 360;
            Height = 108;
            RootCard.Margin = new Thickness(8);
            RootCard.CornerRadius = new CornerRadius(8);
            RootCard.BorderThickness = new Thickness(1);
            RootCard.BoxShadow = BoxShadows.Parse("0 8 24 -8 #66000000");
        }

        RootCard.Classes.Set("Static", windowStyle);

        if (TryGetPlatformHandle() is { } handle && handle.Handle != IntPtr.Zero)
            BackdropNative.SetRoundedCorners(handle.Handle, windowStyle);

        BackdropService.Apply(this);

        // 尺寸可能变化（切换绘制方式），重新贴边避免位置错位
        if (IsVisible)
            PositionOnScreen();
    }

    /// <summary>该弹窗对应的盘符（如 "D:"），用于去重与拔出时回收。</summary>
    public string DriveLetter { get; }

    /// <summary>同角落已有弹窗时的堆叠序号（0 表示贴边），由 App 在显示或重排时设置。</summary>
    public int SlotIndex { get; private set; }

    /// <summary>更新堆叠序号；窗口已显示且位置变化时平滑移动到新槽位。</summary>
    public void SetSlot(int slot)
    {
        var changed = SlotIndex != slot;
        SlotIndex = slot;
        if (IsVisible)
            PositionOnScreen(animate: changed);
    }

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        // 卡片四周留了 8px 阴影边距；卡片式只画底色，整窗式才套用系统材质
        ApplyToastAppearance();

        if (TryComputeTargetPosition(out var target, out var scale))
        {
            if (_animationsEnabled)
            {
                // 从左侧滑入：窗口先停在目标左侧一个卡片宽处，再缓动到目标位置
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
            // 延后一帧再切换到 Show 状态，触发卡片淡入与勾选动画
            Dispatcher.UIThread.Post(() => RootCard.Classes.Add("Show"), DispatcherPriority.Render);
        }
        else
        {
            ShowWithoutAnimation();
        }

        // 用真实流逝时间计时，避免定时器抖动导致高负载下倒计时变慢
        _clock.Restart();
        _lastTick = TimeSpan.Zero;
        _countdownTimer.Start();
    }

    /// <summary>系统关闭动画效果时：直接显示终态，不播放任何入场动画。</summary>
    private void ShowWithoutAnimation()
    {
        RootCard.Transitions = null;
        RootCard.Classes.Add("Show");

        if (RootCard.Classes.Contains("Success"))
        {
            CheckGlyph.Transitions = null;
            CheckGlyph.Opacity = 1;
            CheckGlyph.RenderTransform = TransformOperations.Parse("scale(1)");
            SuccessRing.IsVisible = false;
        }
    }

    /// <summary>
    /// 按设置里的停靠角落把弹窗放到某个屏幕工作区。
    /// 优先使用鼠标所在屏幕，避免老师用扩展屏时弹窗出现在看不见的主屏。
    /// </summary>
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

        // 多个 U 盘同时插入时向远离停靠边的方向堆叠，避免重叠
        var slotOffset = SlotIndex * (int)((Height + 8) * scale);

        target = new PixelPoint(
            left ? area.X + margin : area.Right - width - margin,
            bottom ? area.Bottom - height - margin - slotOffset : area.Y + margin + slotOffset);
        return true;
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
        // 缓出曲线：起步快、收尾慢，慢速滑入不显生硬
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

    /// <summary>鼠标所在的屏幕；取不到时回退到主屏。</summary>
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

        if (_paused) return;

        _remaining -= elapsed;
        var ratio = _duration.TotalMilliseconds <= 0
            ? 0
            : Math.Clamp(_remaining.TotalMilliseconds / _duration.TotalMilliseconds, 0, 1);
        _countdownTransform.ScaleX = ratio;

        if (_remaining <= TimeSpan.Zero)
            Dismiss();
    }

    // 左键点击弹窗 → 打开 U 盘；右键等其它按键不触发（避免误开）
    private void OnToastPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        // 预览窗只展示外观，不打开示例盘符，避免误开真实的同盘符磁盘
        if (!_preview && DataContext is UsbDriveViewModel vm)
            vm.OpenDriveCommand.Execute(null);

        Dismiss();
    }

    // 关闭按钮自行消化按压事件，避免冒泡触发"点击打开 U 盘"
    private void OnCloseButtonPointerPressed(object? sender, PointerPressedEventArgs e) => e.Handled = true;

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Dismiss();

    /// <summary>播放退场动画后关闭窗口（可重复调用）。</summary>
    public void Dismiss()
    {
        if (_dismissed) return;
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

    /// <summary>Windows「显示动画」无障碍设置是否开启；关闭时跳过入场与勾选动画。</summary>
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
