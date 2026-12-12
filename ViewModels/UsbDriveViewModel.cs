using System;
using System.Threading.Tasks;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FluentUSB.Models;

namespace FluentUSB.ViewModels;

/// <summary>单个 U 盘的展示模型，供插入弹窗与主窗口列表共用。</summary>
public partial class UsbDriveViewModel : ObservableObject
{
    public UsbDriveViewModel(UsbDriveInfo drive) => Drive = drive;

    public UsbDriveInfo Drive { get; private set; }

    /// <summary>
    /// 更新卷信息快照，返回卷标/文件系统/总容量是否发生变化。
    /// 仅可用空间变化时也刷新界面，但不视为需要重建托盘与文件浏览器的“身份”变化。
    /// </summary>
    public bool Update(UsbDriveInfo drive)
    {
        if (Drive == drive)
            return false;

        var identityChanged =
            !string.Equals(Drive.VolumeLabel, drive.VolumeLabel, StringComparison.Ordinal) ||
            !string.Equals(Drive.DriveFormat, drive.DriveFormat, StringComparison.OrdinalIgnoreCase) ||
            Drive.TotalSize != drive.TotalSize;

        Drive = drive;
        OnPropertyChanged(nameof(Drive));
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(SizeSummary));
        OnPropertyChanged(nameof(FormatText));
        OnPropertyChanged(nameof(UsageText));
        OnPropertyChanged(nameof(UsagePercent));
        OnPropertyChanged(nameof(FormatUsageText));
        return identityChanged;
    }

    public string DisplayName => Drive.DisplayName;

    public string DriveLetter => Drive.DriveLetter;

    public string SizeSummary => Drive.SizeSummary;

    public string FormatText => Drive.DriveFormat;

    /// <summary>已用 / 总容量，供托盘浮层展示。</summary>
    public string UsageText => Drive.TotalSize > 0
        ? $"已用 {ByteSize.Format(Drive.TotalSize - Drive.FreeSpace)} / {ByteSize.Format(Drive.TotalSize)}"
        : Drive.SizeSummary;

    /// <summary>已用百分比（0-100），供容量进度条。</summary>
    public double UsagePercent => Drive.TotalSize > 0
        ? Math.Clamp((Drive.TotalSize - Drive.FreeSpace) * 100.0 / Drive.TotalSize, 0, 100)
        : 0;

    /// <summary>文件系统与容量放在同一行，避免托盘浮层里出现大片灰色文字。</summary>
    public string FormatUsageText => string.IsNullOrWhiteSpace(Drive.DriveFormat)
        ? UsageText
        : $"{Drive.DriveFormat} | {UsageText}";

    /// <summary>打开 U 盘：M2 起进入内建文件浏览器，不再跳转系统资源管理器。</summary>
    [RelayCommand]
    private void OpenDrive()
    {
        if (Application.Current is App app)
            app.OpenExplorer(Drive);
    }

    /// <summary>安全弹出：失败时由 App 弹出说明窗口。</summary>
    [RelayCommand]
    private async Task EjectDrive()
    {
        if (Application.Current is App app)
            await app.EjectDriveAsync(Drive);
    }
}
