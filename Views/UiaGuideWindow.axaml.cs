using Avalonia.Controls;
using Avalonia.Interactivity;

namespace FluentUSB.Views;

/// <summary>选择 UIA 置顶时的引导窗：说明 UIA 令牌要求，并引导以管理员身份重启一次。</summary>
public partial class UiaGuideWindow : Window
{
    public UiaGuideWindow()
    {
        InitializeComponent();
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close(false);

    private void OnConfirmClick(object? sender, RoutedEventArgs e) => Close(true);
}
