using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using FluentUSB.Services;

namespace FluentUSB.Views;

/// <summary>轻量提示窗：用于弹出失败等需要说明原因的场景；也用于自动关闭的成功提示。</summary>
public partial class MessageWindow : Window
{
    /// <summary>仅供设计器预览使用。</summary>
    public MessageWindow()
    {
        InitializeComponent();
        VisualEffectsService.Attach(this);
    }

    public MessageWindow(string title, string message)
        : this(title, message, null)
    {
    }

    /// <param name="autoCloseAfter">不为 null 时自动关闭，用于成功提示。</param>
    public MessageWindow(string title, string message, TimeSpan? autoCloseAfter)
        : this()
    {
        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;

        if (autoCloseAfter is not { } delay)
            return;

        var timer = new DispatcherTimer { Interval = delay };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            Close();
        };
        Opened += (_, _) => timer.Start();
        Closed += (_, _) => timer.Stop();
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
