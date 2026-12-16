using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FluentUSB.Models;
using FluentUSB.Services;

namespace FluentUSB.ViewModels;

/// <summary>
/// 主窗口视图模型：展示当前已连接的 U 盘，并随插拔事件实时更新。
/// </summary>
public partial class MainWindowViewModel : ObservableObject
{
    public string AppName => "FluentUSB";

    public string Subtitle => "U 盘助手";

    /// <summary>已连接的 U 盘。</summary>
    public ObservableCollection<UsbDriveViewModel> DriveList { get; } = [];

    /// <summary>列表变化（新增/移除/刷新）时触发，供托盘菜单同步。</summary>
    public event Action? DrivesChanged;

    /// <summary>卷标、文件系统或容量变化时触发，供已打开的文件浏览器同步。</summary>
    public event Action<UsbDriveInfo>? DriveUpdated;

    // 已连接期间低频刷新卷信息（格式化/改名不会产生插拔事件）
    private readonly DispatcherTimer _metadataTimer;
    private bool _isRefreshing;
    private int _idleRefreshTicks;

    // 空闲（所有窗口都隐藏）时每 5 个周期刷新一次，即 15 秒，减少托盘常驻时的磁盘访问
    private const int IdleRefreshDivisor = 5;

    public MainWindowViewModel()
    {
        _metadataTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _metadataTimer.Tick += (_, _) => OnMetadataTick();
    }

    /// <summary>
    /// 当前是否有窗口在展示 U 盘信息（由 App 提供）。
    /// 托盘常驻、窗口全部关闭时降低刷新频率；为 null 时视为始终需要刷新。
    /// </summary>
    public Func<bool>? MetadataPollingGate { get; set; }

    private void OnMetadataTick()
    {
        var windowVisible = MetadataPollingGate?.Invoke() ?? true;
        if (!windowVisible && ++_idleRefreshTicks < IdleRefreshDivisor)
            return;

        _idleRefreshTicks = 0;
        _ = RefreshKnownDriveInfoAsync();
    }

    /// <summary>有 U 盘时显示列表，否则显示空状态。</summary>
    [ObservableProperty]
    private bool _hasDrives;

    /// <summary>连点主窗口 5 次后显示示例 U 盘入口（调试用）。</summary>
    [ObservableProperty]
    private bool _isDemoRevealed;

    /// <summary>右上角监听状态文案。</summary>
    public string StatusText =>
        HasDrives ? $"已连接 {DriveList.Count} 个 U 盘" : "尚未连接 U 盘";

    /// <summary>
    /// 重新枚举当前在位的 U 盘并校正列表。
    /// 枚举驱动器会阻塞，放到后台线程，完成后回到 UI 线程更新集合。
    /// 启动时与每次打开主窗口时调用，避免漏掉启动瞬间尚未就绪的盘。
    /// </summary>
    public void RefreshDrives()
    {
        _ = RefreshDrivesAsync();
    }

    /// <summary>U 盘插入（挂载完成后由 UsbDeviceMonitor 调用）。</summary>
    public void AddDrive(UsbDriveInfo drive)
    {
        var existing = DriveList.FirstOrDefault(d => d.DriveLetter == drive.DriveLetter);
        if (existing is not null)
            DriveList.Remove(existing);

        DriveList.Add(new UsbDriveViewModel(drive));
        UpdateState();
    }

    /// <summary>U 盘拔出。</summary>
    public void RemoveDrive(string driveLetter)
    {
        var existing = DriveList.FirstOrDefault(d => d.DriveLetter == driveLetter);
        if (existing is not null)
            DriveList.Remove(existing);

        UpdateState();
    }

    /// <summary>显示示例 U 盘入口（主窗口连点 5 次触发）。</summary>
    public void RevealDemo() => IsDemoRevealed = true;

    /// <summary>把内置示例 U 盘加入列表，便于验证文件浏览器。</summary>
    [RelayCommand]
    private void AddDemoDrive() => AddDrive(DemoDriveCatalog.Drive);

    private async Task RefreshDrivesAsync()
    {
        if (_isRefreshing)
            return;

        _isRefreshing = true;
        try
        {
            var drives = await Task.Run(UsbDriveProbe.EnumerateReadyUsbDrives);
            Dispatcher.UIThread.Post(() => ApplyDriveSnapshots(drives));
        }
        catch (Exception ex)
        {
            Log.Error("刷新已连接 U 盘失败", ex);
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    /// <summary>只重新读取已在列表中的盘符，避免每几秒枚举全部磁盘。</summary>
    private async Task RefreshKnownDriveInfoAsync()
    {
        if (_isRefreshing)
            return;

        var letters = DriveList
            .Where(v => !v.Drive.IsDemo)
            .Select(v => v.DriveLetter[0])
            .ToArray();
        if (letters.Length == 0)
            return;

        _isRefreshing = true;
        try
        {
            var drives = await Task.Run(() => UsbDriveProbe.RefreshSnapshots(letters));

            Dispatcher.UIThread.Post(() => ApplyDriveSnapshots(drives));
        }
        catch (Exception ex)
        {
            Log.Error("刷新 U 盘卷信息失败", ex);
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    private void ApplyDriveSnapshots(UsbDriveInfo[] drives)
    {
        var changed = false;

        foreach (var drive in drives)
        {
            var existing = DriveList.FirstOrDefault(d => d.DriveLetter == drive.DriveLetter);
            if (existing is null)
            {
                // 只补齐缺失的盘；拔出由 UsbDeviceMonitor 事件负责移除
                DriveList.Add(new UsbDriveViewModel(drive));
                changed = true;
            }
            else if (existing.Update(drive))
            {
                // 卷标/文件系统/总容量变化：通知托盘与已打开的文件浏览器
                DriveUpdated?.Invoke(drive);
                changed = true;
            }
        }

        if (changed)
            UpdateState();
    }

    private void UpdateState()
    {
        HasDrives = DriveList.Count > 0;
        OnPropertyChanged(nameof(StatusText));

        // 有真实 U 盘时才轮询卷信息；仅示例盘或全部移除后停掉，避免无谓唤醒磁盘
        if (DriveList.Any(d => !d.Drive.IsDemo))
        {
            if (!_metadataTimer.IsEnabled)
                _metadataTimer.Start();
        }
        else
        {
            _idleRefreshTicks = 0;
            _metadataTimer.Stop();
        }

        DrivesChanged?.Invoke();
    }
}
