using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using FluentUSB.Services;
using FluentUSB.ViewModels;

namespace FluentUSB.Views;

/// <summary>录入翻页笔识别基线：列出当前键盘类设备，确认后保存为基线。</summary>
public partial class PresenterBaselineWindow : Window
{
    private readonly DispatcherTimer _refreshTimer;

    public PresenterBaselineWindow()
    {
        InitializeComponent();
        VisualEffectsService.Attach(this);

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _refreshTimer.Tick += (_, _) => RefreshDevices();

        Opened += (_, _) =>
        {
            RefreshDevices();
            _refreshTimer.Start();
        };
        Closed += (_, _) => _refreshTimer.Stop();
    }

    private void RefreshDevices()
    {
        var records = PresenterDeviceCatalog.EnumerateCurrentKeyboards();
        var items = records
            .Select(r => new PresenterDeviceItemViewModel(r.Info, r.IsInBaseline, r.IsIgnored))
            .ToList();

        DeviceList.ItemsSource = items;
        CountText.Text = $"当前检测到 {items.Count} 个键盘类设备";
        EmptyText.IsVisible = items.Count == 0;
    }

    private void OnRefreshClick(object? sender, RoutedEventArgs e) => RefreshDevices();

    private void OnRecordClick(object? sender, RoutedEventArgs e)
    {
        var count = PresenterDeviceCatalog.RecordBaseline();
        Close(count >= 0);
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close(false);
}
