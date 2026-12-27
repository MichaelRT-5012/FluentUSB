using System;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentUSB.Models;

namespace FluentUSB.Services;

/// <summary>
/// 界面视觉效果档位：解析用户档位、检测系统/远程/触屏环境并按需降级，
/// 通过窗口根元素的样式类（fx-off / fx-light / fx-standard / fx-deluxe 等）驱动 XAML 效果。
/// 同时提供触屏按压反馈与华丽档的鼠标跟随高光，所有装饰都静默降级、失败不影响界面。
/// </summary>
internal static class VisualEffectsService
{
    private const uint SpiGetClientAreaAnimation = 0x1042;
    private const int SmRemoteSession = 0x1000;
    private const int SmDigitizer = 0x5E;
    private const int SmMaximumTouches = 0x5F;
    private const int NidIntegratedTouch = 0x80;
    private const int NidExternalTouch = 0x02;

    [DllImport("user32.dll")]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, out int pvParam, uint fWinIni);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    private static readonly Color AccentColor = Color.FromRgb(0x1E, 0x90, 0xFF);

    /// <summary>环境检测结果发生变化（窗口激活时重新检测）。</summary>
    public static event Action? EnvironmentChanged;

    /// <summary>用户选择的档位。</summary>
    public static VisualEffectsLevel Selected => SettingsStore.Current.VisualEffects;

    /// <summary>当前环境是否支持动画（Windows「动画效果」开关）。</summary>
    public static bool AnimationsEnabled { get; private set; } = true;

    /// <summary>当前是否为远程桌面会话。</summary>
    public static bool IsRemote { get; private set; }

    /// <summary>当前设备是否带触屏。</summary>
    public static bool IsTouch { get; private set; }

    /// <summary>
    /// 实际生效档位：关闭保持关闭；远程桌面/软件渲染环境封顶到轻量；
    /// 触屏不降档，只把鼠标悬停类效果替换为按压反馈。
    /// </summary>
    public static VisualEffectsLevel Effective
    {
        get
        {
            var selected = Selected;
            if (selected == VisualEffectsLevel.Off)
                return VisualEffectsLevel.Off;

            if (IsRemote)
                return VisualEffectsLevel.Light;

            return selected;
        }
    }

    /// <summary>是否达到指定档位（枚举按 Off → Light → Standard → Deluxe 递增）。</summary>
    public static bool IsAtLeast(VisualEffectsLevel level) => Effective >= level;

    /// <summary>是否启用鼠标悬停类效果（标准及以上且不是触屏）。</summary>
    public static bool UseHoverEffects => IsAtLeast(VisualEffectsLevel.Standard) && !IsTouch;

    /// <summary>设置页显示的降级说明；未发生任何精简时为空字符串。</summary>
    public static string NoteText
    {
        get
        {
            var selected = Selected;
            if (selected == VisualEffectsLevel.Off)
                return string.Empty;

            var parts = new System.Collections.Generic.List<string>();
            if (Effective < selected)
                parts.Add("已自动精简部分效果（远程桌面环境）");

            if (!AnimationsEnabled && selected >= VisualEffectsLevel.Standard)
                parts.Add("系统已关闭动画效果，动效已简化");

            if (IsTouch && selected >= VisualEffectsLevel.Standard)
                parts.Add("触屏设备上悬停效果已替换为按压反馈");

            return string.Join(" · ", parts);
        }
    }

    static VisualEffectsService()
    {
        RefreshEnvironment();
    }

    /// <summary>重新检测系统动画开关、远程会话与触屏设备。</summary>
    public static void RefreshEnvironment()
    {
        var animations = true;
        var remote = false;
        var touch = false;

        try
        {
            if (SystemParametersInfoW(SpiGetClientAreaAnimation, 0, out var enabled, 0))
                animations = enabled != 0;
        }
        catch
        {
            animations = true;
        }

        try
        {
            remote = GetSystemMetrics(SmRemoteSession) != 0;
            var digitizer = GetSystemMetrics(SmDigitizer);
            touch = (digitizer & (NidIntegratedTouch | NidExternalTouch)) != 0
                || GetSystemMetrics(SmMaximumTouches) > 0;
        }
        catch
        {
            remote = false;
            touch = false;
        }

        if (animations == AnimationsEnabled && remote == IsRemote && touch == IsTouch)
            return;

        AnimationsEnabled = animations;
        IsRemote = remote;
        IsTouch = touch;
        EnvironmentChanged?.Invoke();
    }

    /// <summary>把当前档位与环境状态写到窗口根元素的样式类上。</summary>
    public static void Apply(Window window)
    {
        try
        {
            var classes = window.Classes;
            classes.Remove("fx-off");
            classes.Remove("fx-light");
            classes.Remove("fx-standard");
            classes.Remove("fx-deluxe");
            classes.Remove("fx-hover");
            classes.Remove("fx-touch");
            classes.Remove("fx-anim");
            classes.Remove("fx-no-anim");

            var level = Effective;
            classes.Add(level switch
            {
                VisualEffectsLevel.Off => "fx-off",
                VisualEffectsLevel.Light => "fx-light",
                VisualEffectsLevel.Standard => "fx-standard",
                _ => "fx-deluxe",
            });

            if (UseHoverEffects)
                classes.Add("fx-hover");

            if (IsTouch)
                classes.Add("fx-touch");

            classes.Add(AnimationsEnabled ? "fx-anim" : "fx-no-anim");
        }
        catch (Exception ex)
        {
            Log.Warn($"应用视觉效果档位失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 让窗口接入档位切换、环境变化、触屏按压反馈与华丽档跟随高光。
    /// 在窗口构造函数中调用一次即可。
    /// </summary>
    public static void Attach(Window window)
    {
        RefreshEnvironment();
        Apply(window);
        _ = new WindowState(window);
    }

    private sealed class WindowState
    {
        private readonly Window _window;
        private readonly Action _settingsHandler;
        private Control? _pressedCard;
        private Control? _spotlightCard;
        private LinearGradientBrush? _spotlightBrush;
        private DateTime _lastSpotlight;

        public WindowState(Window window)
        {
            _window = window;
            _settingsHandler = () => Apply(_window);

            SettingsStore.VisualEffectsChanged += _settingsHandler;
            window.Activated += OnActivated;
            window.Deactivated += OnDeactivated;
            window.PointerExited += OnPointerExited;
            window.Closed += OnClosed;

            window.AddHandler(InputElement.PointerPressedEvent, OnPointerPressed,
                RoutingStrategies.Tunnel, handledEventsToo: true);
            window.AddHandler(InputElement.PointerReleasedEvent, OnPointerReleased,
                RoutingStrategies.Tunnel, handledEventsToo: true);
            window.AddHandler(InputElement.PointerCaptureLostEvent, OnPointerReleased,
                RoutingStrategies.Tunnel, handledEventsToo: true);
            window.AddHandler(InputElement.PointerMovedEvent, OnPointerMoved,
                RoutingStrategies.Tunnel, handledEventsToo: true);
            window.AddHandler(ToggleSwitch.IsCheckedChangedEvent, OnToggleCheckedChanged);
        }

        private void OnActivated(object? sender, EventArgs e)
        {
            RefreshEnvironment();
            Apply(_window);
        }

        private void OnDeactivated(object? sender, EventArgs e)
        {
            RestoreSpotlight();
            ReleasePressedCard();
        }

        private void OnPointerExited(object? sender, PointerEventArgs e) => RestoreSpotlight();

        private void OnClosed(object? sender, EventArgs e)
        {
            SettingsStore.VisualEffectsChanged -= _settingsHandler;
            _window.Activated -= OnActivated;
            _window.Deactivated -= OnDeactivated;
            _window.PointerExited -= OnPointerExited;
            _window.Closed -= OnClosed;
            RestoreSpotlight();
            ReleasePressedCard();
        }

        /// <summary>触屏按压：卡片轻微缩小，抬手回弹。</summary>
        private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            try
            {
                if (e.Pointer.Type != PointerType.Touch)
                    return;

                if (!AnimationsEnabled || Effective < VisualEffectsLevel.Standard)
                    return;

                var card = FindCard(e.Source as Visual);
                if (card is null)
                    return;

                _pressedCard = card;
                card.RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);
                card.RenderTransform = TransformOperations.Parse("scale(0.985)");
            }
            catch
            {
                // 视觉反馈失败不影响交互
            }
        }

        private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
        {
            if (_pressedCard is not null)
                ReleasePressedCard();
        }

        private void ReleasePressedCard()
        {
            if (_pressedCard is not { } card)
                return;

            _pressedCard = null;
            try
            {
                card.RenderTransform = TransformOperations.Parse("scale(1)");
                DispatcherTimer.RunOnce(() =>
                {
                    if (!ReferenceEquals(_pressedCard, card))
                        card.ClearValue(Visual.RenderTransformProperty);
                }, TimeSpan.FromMilliseconds(120));
            }
            catch
            {
                card.ClearValue(Visual.RenderTransformProperty);
            }
        }

        /// <summary>华丽档：卡片描边跟随鼠标位置形成高光；触屏与关闭动画时自动禁用。</summary>
        private void OnPointerMoved(object? sender, PointerEventArgs e)
        {
            try
            {
                if (e.Pointer.Type != PointerType.Mouse
                    || Effective < VisualEffectsLevel.Deluxe
                    || IsTouch
                    || !AnimationsEnabled)
                {
                    RestoreSpotlight();
                    return;
                }

                var now = DateTime.UtcNow;
                if ((now - _lastSpotlight).TotalMilliseconds < 33)
                    return;

                _lastSpotlight = now;

                var card = FindCard(e.Source as Visual);
                if (card is null)
                {
                    RestoreSpotlight();
                    return;
                }

                if (!ReferenceEquals(card, _spotlightCard))
                {
                    RestoreSpotlight();
                    _spotlightCard = card;
                    _spotlightBrush = CreateSpotlightBrush();
                }

                if (_spotlightBrush is null)
                    return;

                var position = e.GetPosition(card);
                var width = card.Bounds.Width <= 0 ? 1 : card.Bounds.Width;
                var height = card.Bounds.Height <= 0 ? 1 : card.Bounds.Height;
                var x = Math.Clamp(position.X / width, 0, 1);
                var y = Math.Clamp(position.Y / height, 0, 1);

                _spotlightBrush.StartPoint = new RelativePoint(
                    Math.Clamp(x - 0.35, -0.2, 1.2), Math.Clamp(y - 0.35, -0.2, 1.2), RelativeUnit.Relative);
                _spotlightBrush.EndPoint = new RelativePoint(
                    Math.Clamp(x + 0.35, -0.2, 1.2), Math.Clamp(y + 0.35, -0.2, 1.2), RelativeUnit.Relative);

                SetBorderBrush(card, _spotlightBrush);
            }
            catch
            {
                RestoreSpotlight();
            }
        }

        private void RestoreSpotlight()
        {
            if (_spotlightCard is not { } card)
                return;

            _spotlightCard = null;
            _spotlightBrush = null;
            try
            {
                switch (card)
                {
                    case Border border:
                        border.ClearValue(Border.BorderBrushProperty);
                        break;
                    case TemplatedControl templated:
                        templated.ClearValue(TemplatedControl.BorderBrushProperty);
                        break;
                }
            }
            catch
            {
                // 忽略恢复失败
            }
        }

        /// <summary>开关打开时做一次轻微脉冲，作为触屏与鼠标共用的确认反馈。</summary>
        private void OnToggleCheckedChanged(object? sender, RoutedEventArgs e)
        {
            try
            {
                if (Effective < VisualEffectsLevel.Standard || !AnimationsEnabled)
                    return;

                if (sender is not ToggleSwitch toggle || !toggle.IsChecked.GetValueOrDefault())
                    return;

                toggle.RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);
                toggle.Transitions = new Transitions
                {
                    new TransformOperationsTransition
                    {
                        Property = Visual.RenderTransformProperty,
                        Duration = TimeSpan.FromMilliseconds(150),
                        Easing = new CubicEaseOut(),
                    },
                };
                toggle.RenderTransform = TransformOperations.Parse("scale(1.08)");

                DispatcherTimer.RunOnce(() =>
                {
                    toggle.RenderTransform = TransformOperations.Parse("scale(1)");
                    DispatcherTimer.RunOnce(() =>
                    {
                        toggle.ClearValue(Visual.RenderTransformProperty);
                        toggle.Transitions = null;
                    }, TimeSpan.FromMilliseconds(180));
                }, TimeSpan.FromMilliseconds(90));
            }
            catch
            {
                // 忽略动画失败
            }
        }

        private static LinearGradientBrush CreateSpotlightBrush() => new()
        {
            StartPoint = new RelativePoint(0.15, 0.15, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0.85, 0.85, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0, AccentColor.R, AccentColor.G, AccentColor.B), 0),
                new GradientStop(Color.FromArgb(0x80, AccentColor.R, AccentColor.G, AccentColor.B), 0.5),
                new GradientStop(Color.FromArgb(0, AccentColor.R, AccentColor.G, AccentColor.B), 1),
            },
        };

        private static void SetBorderBrush(Control card, IBrush brush)
        {
            switch (card)
            {
                case Border border:
                    border.BorderBrush = brush;
                    break;
                case TemplatedControl templated:
                    templated.BorderBrush = brush;
                    break;
            }
        }

        private static Control? FindCard(Visual? source)
        {
            var current = source;
            while (current is not null)
            {
                if (current is Control control && IsCard(control))
                    return control;

                current = current.GetVisualParent();
            }

            return null;
        }

        private static bool IsCard(Control control)
        {
            var classes = control.Classes;
            return classes.Contains("RowCard")
                || classes.Contains("DriveCard")
                || classes.Contains("CardButton")
                || classes.Contains("TrayDriveCard")
                || classes.Contains("DialogCard");
        }
    }
}
