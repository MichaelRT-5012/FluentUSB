using System;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using FluentUSB.Services;
using FluentUSB.ViewModels;

namespace FluentUSB.Views;

/// <summary>
/// U 盘托盘图标的自绘浮层：每台设备一张卡片，底部一行「打开 / 弹出」。
/// 放在光标附近弹出，失去焦点或按 Esc 即关闭。
/// </summary>
public partial class UsbTrayWindow : Window
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Point32
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out Point32 point);

    private bool _opened;

    public UsbTrayWindow()
    {
        InitializeComponent();
        VisualEffectsService.Attach(this);

        Opened += OnOpened;
        // 点到浮层外侧或别的窗口时自动收起
        Deactivated += (_, _) => Close();
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
                Close();
        };
        SizeChanged += (_, _) =>
        {
            if (_opened)
                PositionNearCursor();
        };
    }

    private void OnOpened(object? sender, EventArgs e)
    {
        _opened = true;
        PositionNearCursor();
        RootCard.Classes.Add("Open");

        // 让窗口拿到焦点，否则点空白处不会触发 Deactivated
        Dispatcher.UIThread.Post(() => Focus(), DispatcherPriority.Input);
    }

    /// <summary>把浮层放在光标左上方（托盘通常位于屏幕右下角），并夹在工作区内。</summary>
    private void PositionNearCursor()
    {
        if (!GetCursorPos(out var cursor))
            return;

        var screen = Screens.ScreenFromPoint(new PixelPoint(cursor.X, cursor.Y)) ?? Screens.Primary;
        if (screen is null)
            return;

        var width = (int)Math.Ceiling(Bounds.Width * screen.Scaling);
        var height = (int)Math.Ceiling(Bounds.Height * screen.Scaling);
        if (width <= 0 || height <= 0)
            return;

        var area = screen.WorkingArea;
        var x = cursor.X - width + 16;
        var y = cursor.Y - height - 12;

        x = Math.Clamp(x, area.X + 8, Math.Max(area.X + 8, area.Right - width - 8));
        y = Math.Clamp(y, area.Y + 8, Math.Max(area.Y + 8, area.Bottom - height - 8));

        Position = new PixelPoint(x, y);
    }

    private void OnOpenSystemFolderClick(object? sender, RoutedEventArgs e)
    {
        Close();

        if (Application.Current is App app)
            app.OpenSystemLocation();
    }

    private void OnOpenDriveClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: UsbDriveViewModel drive })
            return;

        Close();

        if (Application.Current is App app)
            app.OpenExplorer(drive.Drive);
    }

    private async void OnEjectDriveClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: UsbDriveViewModel drive })
            return;

        Close();

        if (Application.Current is App app)
            await app.EjectDriveAsync(drive.Drive);
    }
}
