using Avalonia.Controls;
using Avalonia.Interactivity;

namespace FluentUSB.Views;

/// <summary>轻量提示窗：用于弹出失败等需要说明原因的场景。</summary>
public partial class MessageWindow : Window
{
    /// <summary>仅供设计器预览使用。</summary>
    public MessageWindow()
    {
        InitializeComponent();
    }

    public MessageWindow(string title, string message)
        : this()
    {
        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
