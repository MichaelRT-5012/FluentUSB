using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using FluentUSB.Models;
using FluentUSB.Services;

namespace FluentUSB.Controls;

/// <summary>
/// 装饰性环境光：两团柔和径向光晕（标准档一层静态，华丽档两层）。
/// 只用径向渐变绘制（没有分层色带与线条），华丽档让光晕极缓慢地平移并轻微呼吸缩放；
/// 窗口失焦或关闭系统动画时停止变化。作为窗口内容最底层子元素使用，放在其余内容之前。
/// </summary>
public sealed class AmbientGlow : Control
{
    private readonly DispatcherTimer _timer;
    private double _phase;

    public AmbientGlow()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;

        // 20fps 低频刷新，避免持续重绘占用 GPU
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _timer.Tick += (_, _) =>
        {
            if (!VisualEffectsService.AnimationsEnabled
                || VisualEffectsService.Effective < VisualEffectsLevel.Deluxe)
            {
                _timer.Stop();
                return;
            }

            // 窗口失焦或最小化时暂停变化
            if (TopLevel.GetTopLevel(this) is Window { IsActive: false })
                return;

            _phase += 0.05;
            if (_phase >= 1000)
                _phase -= 1000;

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
        var strength = (level == VisualEffectsLevel.Deluxe ? 1.0 : 0.5) * (solid ? 0.35 : 1.0);
        var accent = Color.FromRgb(0x1E, 0x90, 0xFF);
        var light = Color.FromRgb(0x5C, 0xC8, 0xFF);

        // 华丽档：极慢的平移（约 60 秒周期）与轻微呼吸缩放（约 50 秒周期）
        var phase = level == VisualEffectsLevel.Deluxe && VisualEffectsService.AnimationsEnabled ? _phase : 0;
        var driftX = Math.Sin(phase * 0.10) * 0.04;
        var driftY = Math.Cos(phase * 0.08) * 0.03;
        var breathe = 1 + Math.Sin(phase * 0.12) * 0.06;

        var mainCenter = new Point(width * (0.20 + driftX), height * (0.12 + driftY));
        var mainRadius = Math.Max(width, height) * 0.62 * breathe;
        DrawBloom(context, width, height, mainCenter, mainRadius, accent, 0.085 * strength);

        if (level < VisualEffectsLevel.Deluxe)
            return;

        var secondaryCenter = new Point(width * (0.84 - driftX * 0.8), height * (0.90 - driftY * 0.8));
        var secondaryRadius = Math.Max(width, height) * 0.56 * (2 - breathe);
        DrawBloom(context, width, height, secondaryCenter, secondaryRadius, light, 0.065 * strength);
    }

    private static void DrawBloom(
        DrawingContext context, double width, double height, Point center, double radius, Color color, double alpha)
    {
        if (alpha <= 0.004)
            return;

        var centerX = Math.Clamp(center.X / width, -0.5, 1.5);
        var centerY = Math.Clamp(center.Y / height, -0.5, 1.5);
        var radiusX = radius / width;
        var radiusY = radius / height;

        var brush = new RadialGradientBrush
        {
            Center = new RelativePoint(centerX, centerY, RelativeUnit.Relative),
            GradientOrigin = new RelativePoint(centerX, centerY, RelativeUnit.Relative),
            RadiusX = new RelativeScalar(radiusX, RelativeUnit.Relative),
            RadiusY = new RelativeScalar(radiusY, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(ToByte(alpha), color.R, color.G, color.B), 0),
                new GradientStop(Color.FromArgb(ToByte(alpha * 0.55), color.R, color.G, color.B), 0.35),
                new GradientStop(Color.FromArgb(ToByte(alpha * 0.18), color.R, color.G, color.B), 0.7),
                new GradientStop(Color.FromArgb(0, color.R, color.G, color.B), 1),
            },
        };

        context.DrawRectangle(brush, null, new Rect(0, 0, width, height));
    }

    private static byte ToByte(double value) => (byte)Math.Clamp(value * 255, 0, 255);
}
