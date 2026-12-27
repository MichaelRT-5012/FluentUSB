using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using FluentUSB.Models;
using FluentUSB.Services;

namespace FluentUSB.Controls;

/// <summary>
/// 装饰性环境光斑：标准档绘制一层静态柔光，华丽档叠加两层缓慢漂移的柔光。
/// 只用径向叠层纯绘制（不做离屏模糊），不参与命中测试；关闭档/远程环境/关闭系统动画时自动停用。
/// 作为窗口内容的最底层子元素使用，放在其余内容之前即可。
/// </summary>
public sealed class AmbientGlow : Control
{
    private readonly DispatcherTimer _timer;
    private double _phase;

    public AmbientGlow()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;

        // 20fps 低频漂移，避免持续重绘占用 GPU
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _timer.Tick += (_, _) =>
        {
            if (!VisualEffectsService.AnimationsEnabled
                || VisualEffectsService.Effective < VisualEffectsLevel.Deluxe)
            {
                _timer.Stop();
                return;
            }

            // 窗口失焦或最小化时暂停漂移
            if (TopLevel.GetTopLevel(this) is Window { IsActive: false })
                return;

            _phase += 0.025;
            InvalidateVisual();
        };

        AttachedToVisualTree += (_, _) =>
        {
            SettingsStore.VisualEffectsChanged += OnEffectsChanged;
            VisualEffectsService.EnvironmentChanged += OnEffectsChanged;
            UpdateTimer();
            InvalidateVisual();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            SettingsStore.VisualEffectsChanged -= OnEffectsChanged;
            VisualEffectsService.EnvironmentChanged -= OnEffectsChanged;
            _timer.Stop();
        };
    }

    private void OnEffectsChanged()
    {
        UpdateTimer();
        InvalidateVisual();
    }

    private void UpdateTimer()
    {
        if (VisualEffectsService.Effective == VisualEffectsLevel.Deluxe && VisualEffectsService.AnimationsEnabled)
        {
            _timer.Start();
        }
        else
        {
            _timer.Stop();
            _phase = 0;
        }
    }

    public override void Render(DrawingContext context)
    {
        var level = VisualEffectsService.Effective;
        if (level < VisualEffectsLevel.Standard)
            return;

        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width < 2 || height < 2)
            return;

        var solid = SettingsStore.Current.Backdrop == BackdropKind.Solid;
        var strength = (level == VisualEffectsLevel.Deluxe ? 1.0 : 0.55) * (solid ? 0.45 : 1.0);
        var drift = level == VisualEffectsLevel.Deluxe && VisualEffectsService.AnimationsEnabled ? _phase : 0;
        var radius = Math.Max(width, height) * 0.62;
        var accent = Color.FromRgb(0x1E, 0x90, 0xFF);
        var light = Color.FromRgb(0x5C, 0xC8, 0xFF);

        DrawBlob(context,
            new Point(width * (0.16 + 0.05 * Math.Sin(drift)), height * (0.10 + 0.04 * Math.Cos(drift * 0.8))),
            radius, accent, 0.11 * strength);

        if (level == VisualEffectsLevel.Deluxe)
        {
            DrawBlob(context,
                new Point(width * (0.86 + 0.05 * Math.Cos(drift * 0.7)), height * (0.90 + 0.04 * Math.Sin(drift))),
                radius * 0.85, light, 0.08 * strength);
        }
    }

    private static void DrawBlob(DrawingContext context, Point center, double radius, Color color, double alpha)
    {
        const int layers = 9;
        for (var i = 0; i < layers; i++)
        {
            var t = 1.0 - (double)i / layers;
            var r = radius * t;
            var a = alpha * (1.0 - t + 1.0 / layers) * 0.55;
            var brush = new SolidColorBrush(Color.FromArgb(
                (byte)Math.Clamp(a * 255, 0, 255), color.R, color.G, color.B));
            context.DrawEllipse(brush, null, center, r, r);
        }
    }
}
