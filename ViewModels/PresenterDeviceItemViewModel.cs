using CommunityToolkit.Mvvm.ComponentModel;
using FluentUSB.Models;

namespace FluentUSB.ViewModels;

/// <summary>设置页与基线录入窗中展示的一个键盘类 HID 设备。</summary>
public sealed partial class PresenterDeviceItemViewModel : ObservableObject
{
    public PresenterDeviceItemViewModel(PresenterDeviceInfo info, bool isInBaseline, bool isIgnored)
    {
        Info = info;
        _isInBaseline = isInBaseline;
        _isIgnored = isIgnored;
    }

    public PresenterDeviceInfo Info { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    private bool _isInBaseline;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    [NotifyPropertyChangedFor(nameof(ToggleText))]
    private bool _isIgnored;

    public string Name => Info.DisplayName;

    public string IdText => $"VID_{Info.VendorId:X4} / PID_{Info.ProductId:X4}";

    public string StatusText => IsIgnored
        ? "已标记为普通键盘"
        : IsInBaseline
            ? "已在基线中"
            : "未标记（插入时会提示）";

    public string ToggleText => IsIgnored ? "取消标记" : "标记为键盘";

    public void Update(bool isInBaseline, bool isIgnored)
    {
        IsInBaseline = isInBaseline;
        IsIgnored = isIgnored;
    }
}
