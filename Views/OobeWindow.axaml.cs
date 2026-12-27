using System;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using FluentUSB.Models;
using FluentUSB.Services;
using FluentUSB.ViewModels;

namespace FluentUSB.Views;

/// <summary>初次启动引导窗口（OOBE）：四步向导，可在设置「通用」或 --oobe 参数重新打开。</summary>
public partial class OobeWindow : Window, IAppearanceHost
{
    private static readonly TimeSpan InDuration = TimeSpan.FromMilliseconds(280);
    private static readonly TimeSpan OutDuration = TimeSpan.FromMilliseconds(150);

    private OobeViewModel? _viewModel;
    private UsbToastWindow? _previewToast;
    private int _stepIndex;
    private CancellationTokenSource? _stepHideCts;

    public OobeWindow()
    {
        InitializeComponent();

        // 底色由 BackdropService 统一管理，避免主题切换时被主题资源覆盖
        BackdropService.ApplySurface(this);
        VisualEffectsService.Attach(this);

        Opened += (_, _) =>
        {
            BackdropService.Apply(this);
            // 窗口刚出现时先留一小段时间，避免开场动画在窗口可见前就播完
            PlayWelcomeEntrance(startDelayMs: 260);
        };
        ActualThemeVariantChanged += (_, _) => BackdropService.Apply(this);

        Closed += (_, _) =>
        {
            _stepHideCts?.Cancel();
            _previewToast?.Dismiss();

            // 关闭即视为完成引导：落盘后下次启动不会再次自动弹出
            SettingsStore.SaveNow();
        };

        DataContextChanged += OnDataContextChanged;
    }

    public Border? SurfaceHost => Surface;

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.BaselineRequested -= OnBaselineRequested;
            _viewModel.UiaGuideRequested -= OnUiaGuideRequested;
        }

        _viewModel = DataContext as OobeViewModel;
        if (_viewModel is null)
            return;

        _stepIndex = _viewModel.StepIndex;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.BaselineRequested += OnBaselineRequested;
        _viewModel.UiaGuideRequested += OnUiaGuideRequested;
    }

    private async Task<bool> OnBaselineRequested()
    {
        var dialog = new PresenterBaselineWindow();
        return await dialog.ShowDialog<bool>(this);
    }

    private async Task<bool> OnUiaGuideRequested()
    {
        var dialog = new UiaGuideWindow();
        return await dialog.ShowDialog<bool>(this);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(OobeViewModel.StepIndex) || _viewModel is null)
            return;

        var target = _viewModel.StepIndex;
        TransitionSteps(_stepIndex, target);
        _stepIndex = target;
    }

    private Panel SectionPanel(int index) => index switch
    {
        0 => WelcomeSection,
        1 => StartupSection,
        2 => AppearanceSection,
        3 => ZOrderSection,
        _ => ToastSection,
    };

    /// <summary>切换步骤：旧页设置项按顺序甩出，新页设置项带缓动甩入。</summary>
    private void TransitionSteps(int from, int to)
    {
        if (from == to)
            return;

        var outgoing = SectionPanel(from);
        var incoming = SectionPanel(to);
        var direction = to > from ? 1 : -1;

        ContentScroller.Offset = default;
        _stepHideCts?.Cancel();

        // 关闭档或系统关闭动画时直接切换页面
        if (!VisualEffectsService.AnimationsEnabled
            || VisualEffectsService.Effective == VisualEffectsLevel.Off)
        {
            outgoing.IsVisible = false;
            ResetPanel(outgoing);
            incoming.IsVisible = true;
            ResetPanel(incoming);
            if (incoming == WelcomeSection)
                ShowWelcomeAll();
            return;
        }

        incoming.IsVisible = true;

        if (incoming == WelcomeSection)
        {
            ResetPanel(incoming);
            PlayWelcomeEntrance();
        }
        else
        {
            StaggerIn(incoming, direction);
        }

        AnimateOut(outgoing, direction);

        // 甩出结束后隐藏旧页面；快速来回切换时取消，避免误隐藏
        var cts = new CancellationTokenSource();
        _stepHideCts = cts;
        _ = Task.Delay(200, cts.Token).ContinueWith(task =>
        {
            if (task.IsCanceled)
                return;

            Dispatcher.UIThread.Post(() =>
            {
                outgoing.IsVisible = false;
                ResetPanel(outgoing);
            });
        }, TaskScheduler.Default);
    }

    private static void StaggerIn(Panel panel, int direction)
    {
        var targets = panel.Children.OfType<Control>().Where(c => c.IsVisible).ToList();

        foreach (var child in targets)
        {
            child.Transitions = null;
            child.Opacity = 0;
            child.RenderTransform = Offset(direction * 28);
        }

        var index = 0;
        foreach (var child in targets)
        {
            child.Transitions = SlideTransitions(InDuration, TimeSpan.FromMilliseconds(20 * index), overshoot: true);
            child.Opacity = 1;
            child.RenderTransform = Offset(0);
            index++;
        }
    }

    private static void AnimateOut(Panel panel, int direction)
    {
        var targets = panel.Children.OfType<Control>().Where(c => c.IsVisible).ToList();

        foreach (var child in targets)
        {
            child.Transitions = SlideTransitions(OutDuration, TimeSpan.Zero, overshoot: false, entering: false);
            child.Opacity = 0;
            child.RenderTransform = Offset(-direction * 22);
        }
    }

    private static void ResetPanel(Panel panel)
    {
        foreach (var child in panel.Children.OfType<Control>())
        {
            child.Transitions = null;
            child.Opacity = 1;
            child.RenderTransform = null;
        }
    }

    /// <summary>入场用 BackEaseOut 带一点回弹，出场用缓入加速。</summary>
    private static Transitions SlideTransitions(TimeSpan duration, TimeSpan delay, bool overshoot, bool entering = true)
    {
        Easing easing = overshoot
            ? new BackEaseOut()
            : new CubicEaseIn();

        return new Transitions
        {
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = duration,
                Delay = delay,
                Easing = entering ? new SplineEasing(0, 1, 0, 1) : easing,
            },
            new TransformOperationsTransition
            {
                Property = Visual.RenderTransformProperty,
                Duration = duration,
                Delay = delay,
                Easing = easing,
            },
        };
    }

    private static TransformOperations Offset(double x) =>
        TransformOperations.Parse($"translateX({x}px)");

    /// <summary>欢迎页开场：图标放大淡入，名称与按钮依次上滑。</summary>
    private void PlayWelcomeEntrance(int startDelayMs = 0)
    {
        try
        {
            if (!VisualEffectsService.AnimationsEnabled
                || VisualEffectsService.Effective == VisualEffectsLevel.Off)
            {
                ShowWelcomeAll();
                return;
            }

            var items = new (Control Target, string From, string To, int Delay)[]
            {
                (WelcomeIcon, "scale(0.82)", "scale(1)", 40),
                (WelcomeTitle, "translateY(18px)", "translateY(0px)", 180),
                (WelcomeButton, "translateY(24px)", "translateY(0px)", 320),
            };

            foreach (var item in items)
            {
                item.Target.Transitions = null;
                item.Target.Opacity = 0;
                item.Target.RenderTransform = TransformOperations.Parse(item.From);
            }

            void Apply()
            {
                try
                {
                    foreach (var item in items)
                    {
                        var delay = TimeSpan.FromMilliseconds(item.Delay);
                        item.Target.Transitions = new Transitions
                        {
                            new DoubleTransition
                            {
                                Property = Visual.OpacityProperty,
                                Duration = TimeSpan.FromMilliseconds(520),
                                Delay = delay,
                                Easing = new SplineEasing(0, 1, 0, 1),
                            },
                            new TransformOperationsTransition
                            {
                                Property = Visual.RenderTransformProperty,
                                Duration = TimeSpan.FromMilliseconds(620),
                                Delay = delay,
                                Easing = new BackEaseOut(),
                            },
                        };
                        item.Target.Opacity = 1;
                        item.Target.RenderTransform = TransformOperations.Parse(item.To);
                    }
                }
                catch
                {
                    ShowWelcomeAll();
                }
            }

            if (startDelayMs > 0)
            {
                _ = Task.Delay(startDelayMs).ContinueWith(
                    _ => Dispatcher.UIThread.Post(Apply, DispatcherPriority.Render),
                    TaskScheduler.Default);
                return;
            }

            Dispatcher.UIThread.Post(Apply, DispatcherPriority.Render);
        }
        catch
        {
            ShowWelcomeAll();
        }
    }

    private void ShowWelcomeAll()
    {
        foreach (var control in new Control[] { WelcomeIcon, WelcomeTitle, WelcomeButton })
        {
            control.Transitions = null;
            control.Opacity = 1;
            control.RenderTransform = null;
        }
    }

    private void OnNextClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is null)
            return;

        if (_viewModel.IsLastStep)
        {
            Close();
            return;
        }

        _viewModel.GoNext();
    }

    private void OnBackClick(object? sender, RoutedEventArgs e) => _viewModel?.GoBack();

    /// <summary>用示例盘信息预览当前的插入弹窗外观。</summary>
    private void OnPreviewToastClick(object? sender, RoutedEventArgs e)
    {
        _previewToast?.Dismiss();

        var toast = new UsbToastWindow(new UsbDriveInfo(
            "D:", @"D:\", "示例 U 盘", "exFAT",
            15_902_400_000, 3_412_000_000), preview: true);
        toast.Closed += (_, _) =>
        {
            if (ReferenceEquals(_previewToast, toast))
                _previewToast = null;
        };

        _previewToast = toast;
        toast.Show();
    }
}
