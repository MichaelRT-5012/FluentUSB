using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FluentUSB.Models;
using FluentUSB.Services;

namespace FluentUSB.ViewModels;

/// <summary>文件操作进度快照：百分比、当前条目、项目数、字节数与实时速度。</summary>
public sealed record FileOperationProgress(
    double Percent,
    string Detail,
    int DoneItems,
    int TotalItems,
    long DoneBytes,
    long TotalBytes,
    double BytesPerSecond);

/// <summary>列表重建的原因，用于让窗口选择不同的动画。</summary>
public enum FileListChangeKind
{
    Initial,
    Navigation,
    SortColumn,
    SortDirection,
    Grouping,

    /// <summary>折叠/展开某个分组（或全部）：只调整行，不重播整列表动画。</summary>
    GroupToggle,
}

/// <summary>
/// 内建文件浏览器：读取真实 U 盘目录，支持排序、分组、导航与常用文件操作。
/// 示例盘（DEMO:）使用内置数据，只读，不执行真实文件操作。
/// </summary>
public partial class FileExplorerViewModel : ObservableObject
{
    // 固定分组顺序，避免"今天/昨天"等分组的显示顺序随排序方向乱跳
    private static readonly string[] DateGroupOrder = ["今天", "昨天", "本周", "本月", "今年", "更早"];
    private static readonly string[] SizeGroupOrder = ["文件夹", "空", "小", "中", "大", "超大"];

    // 这些类型基本不会有 Shell 缩略图，直接保留图标，避免占用提取队列
    private static readonly HashSet<string> NonThumbnailExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".sys", ".msi", ".lnk", ".url", ".bat", ".cmd", ".ps1", ".txt", ".md",
        ".log", ".ini", ".cfg", ".json", ".xml", ".yaml", ".yml", ".reg",
    };

    private const int MaxThumbnailAttempts = 3;

    private List<FileEntry> _entries = [];
    private readonly List<FileEntry> _displayEntries = [];
    private readonly Comparer<FileEntry> _entryComparer;
    private readonly HashSet<string> _collapsedGroups = new(StringComparer.Ordinal);
    // 跨目录保留的勾选路径：只有关闭窗口或点击顶部「取消」才清空
    private readonly HashSet<string> _selectedPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Stack<string> _backHistory = new();
    private readonly List<string> _clipboardPaths = [];
    private readonly ShellThumbnailService _thumbnails = new();

    private string _currentPath;
    private bool _clipboardIsCut;
    private bool _loadFailed;
    private FileEntry? _selectionAnchor;
    private FileEntry? _renameEntry;
    private CancellationTokenSource? _operationCts;

    // 暂停/继续复制的闸门：Reset 时后台线程阻塞，Set 后继续
    private ManualResetEventSlim? _operationGate;

    public FileExplorerViewModel(UsbDriveInfo drive, bool isSystemLocation)
    {
        Drive = drive;
        IsSystemLocation = isSystemLocation;
        _currentPath = drive.RootPath;
        _entryComparer = Comparer<FileEntry>.Create(CompareEntries);

        // 首次加载放后台：打开窗口时先显示框架，目录读完再填充列表
        _ = LoadDirectoryAsync(FileListChangeKind.Initial);
    }

    /// <summary>列表重建完成，参数说明本次重建的原因。</summary>
    public event Action<FileListChangeKind>? Rebuilt;

    /// <summary>需要明确告知用户的轻量提示（例如剪贴板被占用），由窗口负责展示。</summary>
    public event Action<string>? UserMessage;

    public UsbDriveInfo Drive { get; private set; }

    /// <summary>是否为「系统位置」窗口（浏览本机文件夹而非 U 盘）。</summary>
    public bool IsSystemLocation { get; }

    public bool IsUsbDrive => !IsSystemLocation;

    /// <summary>真实 U 盘（示例盘不算），用于显示复制到系统的快捷按钮。</summary>
    public bool IsRealUsbDrive => IsUsbDrive && !Drive.IsDemo;

    /// <summary>是否显示顶部批量复制操作区。</summary>
    public bool ShowCopyActions => IsSystemLocation || IsRealUsbDrive;

    public string HeaderGlyph => IsSystemLocation ? "\uE8B7" : "\uE88E";

    /// <summary>
    /// 卷标/文件系统/容量变化后同步显示信息；若发生格式化（文件系统或总容量变化），
    /// 当前路径可能已失效，回到根目录重新加载。
    /// </summary>
    public void UpdateDriveInfo(UsbDriveInfo drive)
    {
        if (IsSystemLocation || Drive == drive)
            return;

        var rootChanged =
            !string.Equals(Drive.DriveFormat, drive.DriveFormat, StringComparison.OrdinalIgnoreCase) ||
            Drive.TotalSize != drive.TotalSize;

        Drive = drive;
        OnPropertyChanged(nameof(Drive));
        OnPropertyChanged(nameof(DriveName));
        OnPropertyChanged(nameof(DriveLetter));

        if (!rootChanged)
            return;

        // 格式化后旧路径已失效：清掉跨目录勾选，避免「取消」按钮一直亮着却没有可见勾选项
        _selectedPaths.Clear();
        _backHistory.Clear();
        _collapsedGroups.Clear();
        _currentPath = drive.RootPath;
        _ = LoadDirectoryAsync(FileListChangeKind.Navigation);
        RaiseNavigationStates();
    }

    public string DriveName => Drive.DisplayName;

    public string DriveLetter => Drive.DriveLetter;

    public string PathText => _currentPath;

    public string EmptyHint => _loadFailed ? "无法访问此文件夹" : "此文件夹为空";

    public bool HasItems => _isLoading || _entries.Count > 0;

    public string ItemCountText => $"{_entries.Count} 个项目";

    public bool CanGoUp => ParentPathOf(_currentPath) is not null;

    public bool CanGoBack => _backHistory.Count > 0;

    /// <summary>示例盘不执行真实文件操作。</summary>
    private bool IsRealDrive => !Drive.IsDemo;

    /// <summary>列表实际渲染的行：文件行或分组标题行。整体替换以只触发一次集合变更。</summary>
    [ObservableProperty]
    private ObservableCollection<FileListItem> _items = [];

    [ObservableProperty]
    private FileSortColumn _sortColumn = FileSortColumn.Name;

    [ObservableProperty]
    private bool _sortDescending;

    [ObservableProperty]
    private FileGroupBy _groupBy = FileGroupBy.None;

    /// <summary>删除确认浮层。</summary>
    [ObservableProperty]
    private bool _isDeletePromptVisible;

    [ObservableProperty]
    private string _deletePromptText = string.Empty;

    /// <summary>重命名浮层。</summary>
    [ObservableProperty]
    private bool _isRenamePromptVisible;

    [ObservableProperty]
    private string _renameText = string.Empty;

    /// <summary>长时间文件操作（复制/移动/删除）的进度浮层。</summary>
    [ObservableProperty]
    private bool _isOperationInProgress;

    [ObservableProperty]
    private bool _isOperationIndeterminate;

    [ObservableProperty]
    private string _operationTitle = "正在复制";

    [ObservableProperty]
    private string _operationDetail = string.Empty;

    [ObservableProperty]
    private double _operationPercent;

    [ObservableProperty]
    private string _operationItemsText = string.Empty;

    [ObservableProperty]
    private string _operationSizeText = string.Empty;

    [ObservableProperty]
    private string _operationSpeedText = string.Empty;

    [ObservableProperty]
    private bool _canCancelOperation;

    [ObservableProperty]
    private bool _canPauseOperation;

    [ObservableProperty]
    private bool _isOperationPaused;

    public string OperationPauseText => IsOperationPaused ? "继续" : "暂停";

    public string OperationPercentText =>
        IsOperationIndeterminate ? "—" : $"{OperationPercent:0}%";

    /// <summary>各列宽度：表头与文件行共用，保证列边界完全对齐，并支持拖动表头调整。</summary>
    [ObservableProperty]
    private GridLength _nameColumnWidth = new(1, GridUnitType.Star);

    [ObservableProperty]
    private GridLength _modifiedColumnWidth = new(160);

    [ObservableProperty]
    private GridLength _typeColumnWidth = new(130);

    [ObservableProperty]
    private GridLength _sizeColumnWidth = new(100);

    public bool IsNameSorted => SortColumn == FileSortColumn.Name;

    public bool IsModifiedSorted => SortColumn == FileSortColumn.Modified;

    public bool IsTypeSorted => SortColumn == FileSortColumn.Type;

    public bool IsSizeSorted => SortColumn == FileSortColumn.Size;

    public bool IsAscending => !SortDescending;

    public bool IsDescending => SortDescending;

    public bool IsGroupedByNone => GroupBy == FileGroupBy.None;

    public bool IsGroupedByName => GroupBy == FileGroupBy.Name;

    public bool IsGroupedByModified => GroupBy == FileGroupBy.Modified;

    public bool IsGroupedByType => GroupBy == FileGroupBy.Type;

    public bool IsGroupedBySize => GroupBy == FileGroupBy.Size;

    public string NameSortGlyph => GlyphFor(FileSortColumn.Name);

    public string ModifiedSortGlyph => GlyphFor(FileSortColumn.Modified);

    public string TypeSortGlyph => GlyphFor(FileSortColumn.Type);

    public string SizeSortGlyph => GlyphFor(FileSortColumn.Size);

    // ---------- 导航 ----------

    [RelayCommand]
    private Task GoBack() => TryGoBackAsync();

    /// <summary>返回上一级目录；供窗口先播放退场动画再执行。</summary>
    public async Task<bool> TryGoBackAsync()
    {
        if (_backHistory.Count == 0)
            return false;

        var target = _backHistory.Pop();
        await NavigateToAsync(target, pushHistory: false);
        return true;
    }

    [RelayCommand]
    private Task GoUp() => TryGoUpAsync();

    /// <summary>进入父文件夹；没有父目录时返回 false。</summary>
    public async Task<bool> TryGoUpAsync()
    {
        var parent = ParentPathOf(_currentPath);
        if (parent is null)
            return false;

        await NavigateToAsync(parent, pushHistory: true);
        return true;
    }

    [RelayCommand]
    private Task Refresh() => LoadDirectoryAsync(FileListChangeKind.Navigation);

    /// <summary>双击：文件夹进入下一级，文件交给系统默认程序打开。</summary>
    public async Task OpenAsync(FileEntry entry)
    {
        if (entry.IsDirectory)
        {
            await NavigateToAsync(entry.Path, pushHistory: true);
            return;
        }

        if (Drive.IsDemo)
        {
            Log.Warn($"示例盘文件不执行打开：{entry.Path}");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(entry.Path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Error($"打开文件失败：{entry.Path}", ex);
        }
    }

    private async Task NavigateToAsync(string path, bool pushHistory)
    {
        if (string.Equals(path, _currentPath, StringComparison.OrdinalIgnoreCase))
            return;

        if (pushHistory)
            _backHistory.Push(_currentPath);

        _currentPath = path;
        _collapsedGroups.Clear();
        // 勾选只作用于当前目录：切换目录时清空勾选，跨目录批量收集改用「待复制列表」
        _selectedPaths.Clear();
        await LoadDirectoryAsync(FileListChangeKind.Navigation);
        RaiseNavigationStates();
    }

    private void RaiseNavigationStates()
    {
        OnPropertyChanged(nameof(PathText));
        OnPropertyChanged(nameof(CanGoUp));
        OnPropertyChanged(nameof(CanGoBack));
        GoUpCommand.NotifyCanExecuteChanged();
        GoBackCommand.NotifyCanExecuteChanged();
    }

    private static string? ParentPathOf(string path)
    {
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar);
        var index = trimmed.LastIndexOf(Path.DirectorySeparatorChar);
        if (index <= 0)
            return null;

        var parent = trimmed[..index];
        return parent.EndsWith(':') ? parent + Path.DirectorySeparatorChar : parent;
    }

    /// <summary>是否显示隐藏/系统文件（「查看」菜单）。</summary>
    [ObservableProperty]
    private bool _showHiddenFiles;

    partial void OnShowHiddenFilesChanged(bool value) =>
        // 重新读取当前目录，保留当前排序与分组设置
        _ = LoadDirectoryAsync(FileListChangeKind.Navigation);

    /// <summary>「查看」菜单：切换是否显示隐藏文件。</summary>
    [RelayCommand]
    private void ToggleShowHidden() => ShowHiddenFiles = !ShowHiddenFiles;

    private int _loadVersion;
    private bool _isLoading;

    /// <summary>
    /// 读取目录并重建列表。枚举目录放到后台线程，避免几千个文件的目录卡住 UI；
    /// 读取期间若又发起新的加载，旧结果直接丢弃。
    /// </summary>
    private async Task LoadDirectoryAsync(FileListChangeKind kind)
    {
        // 首次进入目录时先不显示"此文件夹为空"，等后台读完再判断
        if (_entries.Count == 0 && !_isLoading)
        {
            _isLoading = true;
            OnPropertyChanged(nameof(HasItems));
        }

        var version = ++_loadVersion;
        var path = _currentPath;
        var showHidden = ShowHiddenFiles;

        // 切换目录后旧目录的缩略图请求不再有意义，先丢弃排队中的请求
        _thumbnails.CancelPending();

        List<FileEntry> entries;
        var failed = false;

        try
        {
            entries = Drive.IsDemo
                ? [.. DemoDriveCatalog.CreateEntries(path)]
                : await Task.Run(() => ReadRealDirectory(path, showHidden));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            entries = [];
            failed = true;
            Log.Error($"读取目录失败：{path}", ex);
        }

        // 读取期间已经切换到别的目录（或又刷新了一次），丢弃这次结果
        if (version != _loadVersion)
            return;

        _loadFailed = failed;
        _isLoading = false;
        _entries = entries;
        _selectionAnchor = null;

        // 勾选仅属于当前目录：刷新、排序、显示隐藏文件时按路径恢复，
        // 已不在当前列表中的路径（被删除或隐藏）同步剔除，保证「取消」按钮与批量操作状态一致
        var presentPaths = new HashSet<string>(_entries.Select(e => e.Path), StringComparer.OrdinalIgnoreCase);
        _selectedPaths.RemoveWhere(path => !presentPaths.Contains(path));
        foreach (var entry in _entries)
            entry.IsSelected = _selectedPaths.Contains(entry.Path);

        OnPropertyChanged(nameof(EmptyHint));
        Rebuild(kind);
        RaiseCommandStates();
    }

    /// <summary>为实际生成的文件行请求缩略图（仅文件、非示例盘、设置开启时）。</summary>
    public void RequestThumbnail(FileEntry entry)
    {
        if (!SettingsStore.Current.ShowFileThumbnails || Drive.IsDemo)
            return;

        if (entry.IsDirectory || entry.HasThumbnail || entry.ThumbnailRequested)
            return;

        if (NonThumbnailExtensions.Contains(Path.GetExtension(entry.Path)))
            return;

        entry.ThumbnailRequested = true;
        entry.ThumbnailAttempts++;
        var generation = ++entry.ThumbnailGeneration;
        var attempt = entry.ThumbnailAttempts;

        _thumbnails.Request(entry.Path, entry.Modified.Ticks, entry.Size, bitmap =>
        {
            // 请求已取消或已重新发起，丢弃旧结果
            if (generation != entry.ThumbnailGeneration)
                return;

            if (!SettingsStore.Current.ShowFileThumbnails)
                return;

            if (bitmap is not null)
            {
                entry.Thumbnail = bitmap;
                return;
            }

            // 提取失败可能只是 Shell 暂时忙碌或文件正被占用：允许之后重新请求，并自动重试有限次数
            entry.ThumbnailRequested = false;
            if (attempt < MaxThumbnailAttempts)
                ScheduleThumbnailRetry(entry, generation, attempt);
        });
    }

    /// <summary>取消某个文件尚未完成的缩略图请求（行滚出视野或复用到其它文件时调用）。</summary>
    public void CancelThumbnail(FileEntry entry)
    {
        if (entry.HasThumbnail)
            return;

        entry.ThumbnailGeneration++;
        entry.ThumbnailRequested = false;
        _thumbnails.Cancel(entry.Path, entry.Modified.Ticks, entry.Size);
    }

    private void ScheduleThumbnailRetry(FileEntry entry, int generation, int attempt)
    {
        DispatcherTimer.RunOnce(() =>
        {
            if (generation != entry.ThumbnailGeneration)
                return;

            if (!SettingsStore.Current.ShowFileThumbnails || Drive.IsDemo)
                return;

            if (entry.HasThumbnail || entry.ThumbnailRequested || !_entries.Contains(entry))
                return;

            RequestThumbnail(entry);
        }, TimeSpan.FromMilliseconds(600 * attempt));
    }

    /// <summary>关闭缩略图时清掉当前目录已有的缩略图并丢弃排队请求；重新开启由窗口为可见行补请求。</summary>
    public void OnThumbnailSettingChanged()
    {
        if (SettingsStore.Current.ShowFileThumbnails)
            return;

        _thumbnails.CancelPending();
        foreach (var entry in _entries)
        {
            entry.ThumbnailGeneration++;
            entry.ThumbnailRequested = false;
            entry.ThumbnailAttempts = 0;
            entry.Thumbnail = null;
        }
    }

    /// <summary>窗口关闭时释放缩略图提取线程与缓存。</summary>
    public void Dispose() => _thumbnails.Dispose();

    /// <summary>把当前目录条目的勾选状态同步到跨目录集合。</summary>
    private void SyncSelectionFromCurrentEntries()
    {
        foreach (var entry in _entries)
        {
            if (entry.IsSelected)
                _selectedPaths.Add(entry.Path);
            else
                _selectedPaths.Remove(entry.Path);
        }
    }

    private static List<FileEntry> ReadRealDirectory(string path, bool showHidden)
    {
        var result = new List<FileEntry>();

        foreach (var info in new DirectoryInfo(path).EnumerateFileSystemInfos())
        {
            try
            {
                var hidden = IsHiddenOrSystem(info);
                if (!showHidden && hidden)
                    continue;

                if (info is DirectoryInfo directory)
                    result.Add(new FileEntry(directory.FullName, directory.Name, true, directory.LastWriteTime, 0, hidden));
                else if (info is FileInfo file)
                    result.Add(new FileEntry(file.FullName, file.Name, false, file.LastWriteTime, file.Length, hidden));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 个别条目读取失败时跳过，不影响整个目录
            }
        }

        return result;
    }

    /// <summary>隐藏或系统属性任一存在即视为默认不显示。</summary>
    private static bool IsHiddenOrSystem(FileSystemInfo info)
    {
        try
        {
            return (info.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // ---------- 选择 ----------

    public void SelectEntry(FileEntry entry, bool ctrl, bool shift)
    {
        if (shift && _selectionAnchor is not null)
        {
            var anchorIndex = _displayEntries.IndexOf(_selectionAnchor);
            var index = _displayEntries.IndexOf(entry);

            if (anchorIndex >= 0 && index >= 0)
            {
                ClearSelection(resetAnchor: false);
                var start = Math.Min(anchorIndex, index);
                var end = Math.Max(anchorIndex, index);

                for (var i = start; i <= end; i++)
                    _displayEntries[i].IsSelected = true;
            }
            else
            {
                // 锚点已不在当前可见列表（如分组被折叠）：退回普通单选
                ClearSelection(resetAnchor: false);
                entry.IsSelected = true;
                _selectionAnchor = entry;
            }
        }
        else if (ctrl)
        {
            entry.IsSelected = !entry.IsSelected;
            _selectionAnchor = entry;
        }
        else
        {
            ClearSelection(resetAnchor: false);
            entry.IsSelected = true;
            _selectionAnchor = entry;
        }

        SyncSelectionFromCurrentEntries();
        RaiseCommandStates();
    }

    public void ClearSelection()
    {
        ClearSelection(resetAnchor: true);
        _selectedPaths.Clear();
        RaiseCommandStates();
    }

    /// <summary>
    /// 点击列表空白处：只取消当前目录里看得见的选中，
    /// 其它目录记住的勾选仍保留（全局清空只由顶部「取消」或关闭窗口触发）。
    /// </summary>
    public void ClearVisibleSelection()
    {
        ClearSelection(resetAnchor: true);
        SyncSelectionFromCurrentEntries();
        RaiseCommandStates();
    }

    /// <summary>顶部菜单「取消」：清空当前勾选项目。</summary>
    [RelayCommand]
    private void CancelSelection() => ClearSelection();

    /// <summary>复选框点选后由视图调用：同步勾选集合并刷新命令状态。</summary>
    public void NotifySelectionChanged()
    {
        SyncSelectionFromCurrentEntries();
        RaiseCommandStates();
    }

    [RelayCommand]
    private void SelectAll()
    {
        foreach (var entry in _entries)
            entry.IsSelected = true;

        SyncSelectionFromCurrentEntries();
        RaiseCommandStates();
    }

    private void ClearSelection(bool resetAnchor)
    {
        foreach (var entry in _entries)
            entry.IsSelected = false;

        if (resetAnchor)
            _selectionAnchor = null;
    }

    private List<FileEntry> SelectedEntries => _entries.Where(e => e.IsSelected).ToList();

    // ---------- 待复制列表（跨文件夹收集，用于批量复制） ----------

    /// <summary>待复制列表：跨文件夹收集要一起复制的项目，随窗口会话保存。</summary>
    public ObservableCollection<PendingCopyItem> PendingCopies { get; } = [];

    public bool CanUsePendingCopies => !Drive.IsDemo;

    public bool HasPendingCopies => PendingCopies.Count > 0;

    public bool IsPendingCopiesEmpty => PendingCopies.Count == 0;

    public int PendingCopiesCount => PendingCopies.Count;

    public string PendingCopiesTitle =>
        HasPendingCopies ? $"待复制列表（{PendingCopies.Count} 项）" : "待复制列表";

    [RelayCommand(CanExecute = nameof(CanAddToPendingCopies))]
    private void AddSelectionToPendingCopies()
    {
        if (!CanAddToPendingCopies())
            return;

        foreach (var entry in SelectedEntries)
        {
            if (PendingCopies.Any(p => string.Equals(p.Path, entry.Path, StringComparison.OrdinalIgnoreCase)))
                continue;

            PendingCopies.Add(new PendingCopyItem(
                entry.Path,
                entry.Name,
                Path.GetDirectoryName(entry.Path) ?? string.Empty,
                entry.IsDirectory));
        }

        // 已加入待复制列表的当前勾选清空，方便继续浏览其它文件夹收集
        ClearSelection();
        NotifyPendingCopiesChanged();
    }

    private bool CanAddToPendingCopies() =>
        IsRealDrive && !IsOperationInProgress && !IsConflictPromptVisible && _entries.Any(e => e.IsSelected);

    [RelayCommand]
    private void RemovePendingCopy(PendingCopyItem? item)
    {
        if (item is not null && PendingCopies.Remove(item))
            NotifyPendingCopiesChanged();
    }

    [RelayCommand]
    private void ClearPendingCopies()
    {
        if (PendingCopies.Count == 0)
            return;

        PendingCopies.Clear();
        NotifyPendingCopiesChanged();
    }

    /// <summary>
    /// 把待复制列表中的全部项目复制到指定目录。
    /// 全部成功才清空列表；取消或部分失败时保留，便于重试。
    /// </summary>
    public async Task<bool> CopyPendingCopiesToAsync(string targetDirectory)
    {
        if (IsOperationInProgress || IsConflictPromptVisible || string.IsNullOrWhiteSpace(targetDirectory))
            return false;

        if (PendingCopies.Count == 0)
            return false;

        var missing = PendingCopies
            .Where(p => !File.Exists(p.Path) && !Directory.Exists(p.Path))
            .ToList();

        foreach (var item in missing)
            PendingCopies.Remove(item);

        if (missing.Count > 0)
        {
            NotifyPendingCopiesChanged();
            UserMessage?.Invoke($"待复制列表中有 {missing.Count} 项已不存在，已自动移除。");
        }

        var sources = PendingCopies.Select(p => p.Path).ToList();
        if (sources.Count == 0)
            return false;

        var completed = await RunTransferAsync(sources, targetDirectory,
            isCut: false, clearClipboardWhenDone: false);

        if (completed && !_lastTransferHadFailures)
        {
            PendingCopies.Clear();
            NotifyPendingCopiesChanged();
        }

        return completed;
    }

    private void NotifyPendingCopiesChanged()
    {
        OnPropertyChanged(nameof(HasPendingCopies));
        OnPropertyChanged(nameof(IsPendingCopiesEmpty));
        OnPropertyChanged(nameof(PendingCopiesCount));
        OnPropertyChanged(nameof(PendingCopiesTitle));
        AddSelectionToPendingCopiesCommand.NotifyCanExecuteChanged();
    }

    // ---------- 文件操作 ----------

    [RelayCommand(CanExecute = nameof(CanModify))]
    private async Task NewFolder()
    {
        try
        {
            var path = UniqueDestination(_currentPath, "新建文件夹", isDirectory: true);
            Directory.CreateDirectory(path);

            await LoadDirectoryAsync(FileListChangeKind.Navigation);

            var created = _entries.FirstOrDefault(e =>
                string.Equals(e.Path, path, StringComparison.OrdinalIgnoreCase));
            if (created is not null)
                SelectEntry(created, ctrl: false, shift: false);
        }
        catch (Exception ex)
        {
            Log.Error($"新建文件夹失败：{_currentPath}", ex);
        }
    }

    [RelayCommand(CanExecute = nameof(CanCopyOrCut))]
    private void Copy()
    {
        SetClipboard(SelectedEntries.Select(e => e.Path).ToList(), cut: false);
    }

    [RelayCommand(CanExecute = nameof(CanCopyOrCut))]
    private void Cut()
    {
        SetClipboard(SelectedEntries.Select(e => e.Path).ToList(), cut: true);
    }

    private void SetClipboard(List<string> paths, bool cut)
    {
        _clipboardPaths.Clear();
        _clipboardPaths.AddRange(paths);
        _clipboardIsCut = cut;

        // 同步写入系统剪贴板，让资源管理器也能直接粘贴
        if (!FileClipboard.TrySetFiles(paths, cut))
            UserMessage?.Invoke("系统剪贴板正被其他程序占用，本次复制/剪切只在本窗口内有效，请稍后再试。");

        RaiseCommandStates();
    }

    /// <summary>
    /// 粘贴：优先使用系统剪贴板（可与资源管理器互通），其次用应用内剪贴板。
    /// 复制/移动在后台线程执行并通过进度浮层反馈，避免卡住界面。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanPaste))]
    private async Task PasteAsync()
    {
        var (sources, isCut, status) = await ResolveClipboardAsync();

        if (sources.Count == 0)
        {
            if (status == ClipboardStatus.Busy)
                UserMessage?.Invoke("系统剪贴板正被其他程序占用，请稍后再试。");

            return;
        }

        await RunTransferAsync(sources, _currentPath, isCut, clearClipboardWhenDone: true);
    }

    /// <summary>拖放进入窗口：把外部/内部文件复制或移动到目标目录。</summary>
    public Task DropTransferAsync(IReadOnlyList<string> sources, string targetDirectory, bool move) =>
        RunTransferAsync(sources, targetDirectory, move, clearClipboardWhenDone: false);

    /// <summary>把当前目录中勾选的项目复制到指定目录（系统位置 / 桌面 / U 盘）。</summary>
    public Task<bool> CopySelectionToAsync(string targetDirectory)
    {
        if (IsOperationInProgress || IsConflictPromptVisible || string.IsNullOrWhiteSpace(targetDirectory))
            return Task.FromResult(false);

        var sources = SelectedEntries.Select(e => e.Path).ToList();
        if (sources.Count == 0)
            return Task.FromResult(false);

        return RunTransferAsync(sources, targetDirectory, isCut: false, clearClipboardWhenDone: false);
    }

    /// <summary>拖动某一行时参与拖拽的路径：已选中则拖动整个选择，否则只拖该行。</summary>
    public IReadOnlyList<string> GetDragPaths(FileEntry entry) =>
        entry.IsSelected
            ? SelectedEntries.Select(e => e.Path).ToList()
            : [entry.Path];

    public bool IsDemoDrive => Drive.IsDemo;

    public bool CanAcceptDrop => IsRealDrive && !IsOperationInProgress && !IsConflictPromptVisible;

    private async Task<bool> RunTransferAsync(IReadOnlyList<string> sources, string targetDirectory,
        bool isCut, bool clearClipboardWhenDone)
    {
        if (IsOperationInProgress || IsConflictPromptVisible)
            return false;

        _lastTransferHadFailures = false;
        var plans = new List<PastePlan>();
        var skippedSameLocation = 0;

        foreach (var source in sources)
        {
            var isDirectory = Directory.Exists(source);
            if (!isDirectory && !File.Exists(source))
                continue;

            // 不能把文件夹复制/移动到它自己或它的子目录里
            if (isDirectory && IsSameOrChild(targetDirectory, source))
            {
                skippedSameLocation++;
                continue;
            }

            // 复制/移动文件到它原来所在的目录，或剪切到原目录，等同于不操作（与资源管理器一致）
            var sourceParent = Path.GetDirectoryName(source.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var normalizedTarget = targetDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if ((isCut || !isDirectory) && string.Equals(sourceParent, normalizedTarget, StringComparison.OrdinalIgnoreCase))
            {
                skippedSameLocation++;
                continue;
            }

            plans.Add(new PastePlan(source, isDirectory));
        }

        if (plans.Count == 0)
        {
            Log.Info($"拖放：没有可复制的项目（源 {sources.Count} 项，跳过同位置 {skippedSameLocation} 项，目标={targetDirectory}）");
            if (skippedSameLocation > 0)
                UserMessage?.Invoke("这些项目已经在目标文件夹中，无需复制或移动。");
            return false;
        }

        // 目标不存在或不可写（U 盘写保护、只读属性、权限不足）时提前拦截，
        // 避免开始后再逐个失败，用户却只看到进度条消失。
        if (!Directory.Exists(targetDirectory))
        {
            UserMessage?.Invoke("目标文件夹不存在，可能已被移动或删除。");
            return false;
        }

        if (!IsDirectoryWritable(targetDirectory, out var writeError))
        {
            Log.Error($"目标位置不可写：{targetDirectory}（{writeError}）");
            UserMessage?.Invoke($"无法写入目标位置：{writeError}");
            return false;
        }

        _operationCts = new CancellationTokenSource();
        _operationGate = new ManualResetEventSlim(true);
        var token = _operationCts.Token;
        var cancelled = false;
        var resolved = true;

        Log.Info($"开始{(isCut ? "移动" : "复制")} {plans.Count} 项 → {targetDirectory}");

        BeginOperation(isCut ? "正在移动" : "正在复制", "正在检查重名项目…", canCancel: true, canPause: false);

        var progress = new Progress<FileOperationProgress>(value =>
        {
            IsOperationIndeterminate = false;
            OperationPercent = value.Percent;
            OperationDetail = value.Detail;
            OperationItemsText = $"{value.DoneItems} / {value.TotalItems} 个项目";
            OperationSizeText = $"{ByteSize.Format(value.DoneBytes)} / {ByteSize.Format(value.TotalBytes)}";
            OperationSpeedText = IsOperationPaused
                ? "已暂停"
                : value.BytesPerSecond > 0
                    ? $"{ByteSize.Format((long)value.BytesPerSecond)}/s"
                    : string.Empty;
        });

        (int Succeeded, int Failed) result = default;

        try
        {
            var plan = await Task.Run(() => BuildTransferPlan(plans, targetDirectory, token), token);

            if (plan.Conflicts.Count > 0)
            {
                // 先收起进度浮层，让用户处理重名冲突；处理完再恢复进度浮层执行
                EndOperation();
                var choices = await PromptConflictsAsync(plan.Conflicts);
                if (choices is null)
                {
                    cancelled = true;
                    resolved = false;
                }
                else
                {
                    plan.Choices = choices;
                }
            }

            if (resolved)
            {
                BeginOperation(isCut ? "正在移动" : "正在复制", "正在准备…", canCancel: true, canPause: true);
                result = await Task.Run(() => ExecuteTransferPlan(plan, isCut, progress, token), token);
                Log.Info($"{(isCut ? "移动" : "复制")}完成：成功 {result.Succeeded} 项，失败 {result.Failed} 项 → {targetDirectory}");
            }
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        catch (Exception ex)
        {
            _lastTransferHadFailures = true;
            Log.Error("文件传输失败", ex);
            UserMessage?.Invoke("文件操作未能完成，请稍后重试；详细信息已写入日志。");
        }
        finally
        {
            _operationCts?.Dispose();
            _operationCts = null;
            _operationGate?.Dispose();
            _operationGate = null;
            IsOperationPaused = false;
            EndOperation();
        }

        if (!resolved)
            return false;

        // 被移走的源路径已不存在，要从跨目录勾选集合里移除，避免「取消」按钮一直亮着
        if (isCut)
        {
            foreach (var plan in plans)
            {
                if (!File.Exists(plan.Source) && !Directory.Exists(plan.Source))
                    _selectedPaths.Remove(plan.Source);
            }
        }

        if (isCut && !cancelled && clearClipboardWhenDone)
        {
            // 只有全部源都移走才清空剪贴板；有跳过或失败时保留，方便用户重新粘贴
            var allMoved = plans.All(p => !File.Exists(p.Source) && !Directory.Exists(p.Source));
            if (allMoved)
            {
                _clipboardPaths.Clear();
                _clipboardIsCut = false;
                FileClipboard.Clear();
            }
        }

        await LoadDirectoryAsync(FileListChangeKind.Navigation);

        _lastTransferHadFailures = result.Failed > 0;

        // 逐个条目失败不再静默：结束后统一告知，避免用户以为全部成功
        if (!cancelled && result.Failed > 0)
        {
            var verb = isCut ? "移动" : "复制";
            UserMessage?.Invoke(result.Succeeded == 0
                ? $"有 {result.Failed} 个项目未能{verb}，可能是权限不足、来源被占用或目标不可写。"
                : $"已{verb} {result.Succeeded} 项，另有 {result.Failed} 项未能完成。");
        }

        return !cancelled;
    }

    /// <summary>目标目录写入探测：U 盘写保护、只读属性或权限不足时提前拦截。</summary>
    private static bool IsDirectoryWritable(string directory, out string reason)
    {
        var probe = Path.Combine(directory, $".fluentusb-write-test-{Guid.NewGuid():N}.tmp");

        try
        {
            using (File.Create(probe))
            {
            }

            reason = string.Empty;
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            reason = "没有写入权限，或 U 盘处于写保护状态。";
            return false;
        }
        catch (Exception ex)
        {
            reason = ex.Message;
            return false;
        }
        finally
        {
            try
            {
                if (File.Exists(probe))
                    File.Delete(probe);
            }
            catch
            {
                // 探测文件删不掉时忽略，不影响主流程
            }
        }
    }

    /// <summary>
    /// 解析粘贴源：优先系统剪贴板（可与资源管理器互通），其次应用内剪贴板。
    /// 读取放在后台 STA 线程，剪贴板被占用时最多重试约 125ms，期间不阻塞 UI。
    /// </summary>
    private async Task<(List<string> Paths, bool Cut, ClipboardStatus Status)> ResolveClipboardAsync()
    {
        var (system, systemCut, status) = await Task.Run(() =>
        {
            List<string> paths = [];
            var cut = false;
            var readStatus = ClipboardStatus.Empty;

            RunSta(() => paths = FileClipboard.GetFiles(out cut, out readStatus));

            return (paths, cut, readStatus);
        });

        if (system.Count > 0)
            return (system, systemCut, ClipboardStatus.Ok);

        // 系统剪贴板被占用且应用内也没有内容时，交给调用方提示用户
        if (status == ClipboardStatus.Busy && _clipboardPaths.Count == 0)
            return ([], false, ClipboardStatus.Busy);

        return ([.. _clipboardPaths], _clipboardIsCut, status);
    }

    [RelayCommand]
    private void CancelOperation() => _operationCts?.Cancel();

    [RelayCommand]
    private void TogglePauseOperation()
    {
        if (_operationGate is null)
            return;

        if (IsOperationPaused)
        {
            IsOperationPaused = false;
            _operationGate.Set();
            return;
        }

        IsOperationPaused = true;
        OperationSpeedText = "已暂停";
        _operationGate.Reset();
    }

    /// <summary>后台写入循环在每个分块/每个条目前调用；暂停时阻塞，取消时抛出。</summary>
    private void WaitIfPaused(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _operationGate?.Wait(token);
        token.ThrowIfCancellationRequested();
    }

    private void BeginOperation(string title, string detail, bool canCancel, bool canPause)
    {
        OperationTitle = title;
        OperationDetail = detail;
        OperationItemsText = string.Empty;
        OperationSizeText = string.Empty;
        OperationSpeedText = string.Empty;
        OperationPercent = 0;
        IsOperationIndeterminate = true;
        IsOperationPaused = false;
        CanCancelOperation = canCancel;
        CanPauseOperation = canPause;
        IsOperationInProgress = true;
    }

    private void EndOperation() => IsOperationInProgress = false;

    [RelayCommand(CanExecute = nameof(CanCopyOrCut))]
    private void Delete()
    {
        var selected = SelectedEntries;
        if (selected.Count == 0)
            return;

        DeletePromptText = selected.Count == 1
            ? $"确定要删除“{selected[0].Name}”吗？"
            : $"确定要删除选中的 {selected.Count} 个项目吗？";

        IsDeletePromptVisible = true;
    }

    [RelayCommand]
    private async Task ConfirmDeleteAsync()
    {
        var selected = SelectedEntries;
        IsDeletePromptVisible = false;

        if (selected.Count == 0)
            return;

        var paths = selected.Select(e => e.Path).ToList();

        BeginOperation("正在删除",
            selected.Count == 1 ? selected[0].Name : $"已选择 {selected.Count} 个项目",
            canCancel: false, canPause: false);

        var deleted = false;
        try
        {
            // SHFileOperation 要求 STA，放到独立的 STA 线程执行
            await Task.Run(() => RunSta(() => Recycle(paths)));
            deleted = true;
        }
        catch (Exception ex)
        {
            Log.Error("删除到回收站失败", ex);
            UserMessage?.Invoke("删除失败，部分项目可能正被占用或没有权限。");
        }
        finally
        {
            EndOperation();
        }

        if (deleted)
        {
            foreach (var path in paths)
                _selectedPaths.Remove(path);
        }

        await LoadDirectoryAsync(FileListChangeKind.Navigation);
    }

    private static void RunSta(Action action)
    {
        Exception? error = null;

        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        })
        {
            IsBackground = true,
        };

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (error is not null)
            throw error;
    }

    // ---------- 粘贴执行（后台线程） ----------

    private sealed record PastePlan(string Source, bool IsDirectory);

    private sealed class OperationReporter
    {
        private readonly IProgress<FileOperationProgress> _progress;
        private readonly Stopwatch _watch = Stopwatch.StartNew();
        private TimeSpan _lastReport = TimeSpan.Zero;
        private TimeSpan _lastSpeedTick = TimeSpan.Zero;
        private long _lastSpeedBytes;
        private double _bytesPerSecond;

        public OperationReporter(IProgress<FileOperationProgress> progress) => _progress = progress;

        public void Report(string detail, long doneBytes, long totalBytes, int doneItems, int totalItems,
            bool force = false)
        {
            var now = _watch.Elapsed;

            // 约每 200ms 采样一次瞬时速度，再做平滑，避免数字剧烈跳动
            var speedWindow = now - _lastSpeedTick;
            if (speedWindow.TotalMilliseconds >= 200)
            {
                var instant = (doneBytes - _lastSpeedBytes) / speedWindow.TotalSeconds;
                _bytesPerSecond = _bytesPerSecond <= 0 ? instant : _bytesPerSecond * 0.6 + instant * 0.4;
                _lastSpeedBytes = doneBytes;
                _lastSpeedTick = now;
            }

            // 限制刷新频率，避免海量小文件把 UI 线程淹没
            if (!force && now - _lastReport < TimeSpan.FromMilliseconds(80))
                return;

            _lastReport = now;

            var percent = EstimatePercent(doneBytes, totalBytes, doneItems, totalItems);

            // 未真正完成前最多显示 99%：既避免四舍五入提前显示 100%，也保留收尾空间
            if (doneBytes < totalBytes || doneItems < totalItems)
                percent = Math.Min(percent, 99);

            _progress.Report(new FileOperationProgress(percent, detail, doneItems, totalItems,
                doneBytes, totalBytes, _bytesPerSecond));
        }

        /// <summary>
        /// 把「每个文件的固定开销」折算成等效字节，与真实字节数一起作为工作量。
        /// 小文件多时条目开销占主导，进度不会被少量字节拖住；
        /// 大文件为主时字节量占主导，进度随写入平滑前进。
        /// 与按「实时条目速度」加权相比，这个模型不会在复制单个大文件期间
        /// 因为条目速度降为零而把剩余工作量无限放大，从而避免长时间卡在 99%。
        /// </summary>
        private static double EstimatePercent(long doneBytes, long totalBytes, int doneItems, int totalItems)
        {
            var totalWork = totalBytes + (long)totalItems * PerItemOverheadBytes;
            if (totalWork <= 0)
                return 0;

            var doneWork = doneBytes + (long)doneItems * PerItemOverheadBytes;
            return Math.Clamp(doneWork * 100.0 / totalWork, 0, 100);
        }

        // 每个文件除内容以外的固定开销（创建、关闭刷新、时间戳等）折算成等效字节。
        // 取值约等于 USB 写入速度下数毫秒的耗时，用于在字节量与小文件数之间取得平衡。
        private const long PerItemOverheadBytes = 256 * 1024;
    }

    private void CopyFileWithProgress(string source, string destination,
        ref long doneBytes, ref int doneItems, long totalBytes, int totalItems,
        OperationReporter reporter, byte[] buffer, CancellationToken token)
    {
        WaitIfPaused(token);

        try
        {
            // 已自行按 1MB 分块读写，FileStream 不再叠加内部缓冲区（海量小文件时省掉每文件 2MB 分配）
            using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                1, FileOptions.SequentialScan);
            using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 1);

            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                WaitIfPaused(token);
                output.Write(buffer, 0, read);
                doneBytes += read;
                reporter.Report($"正在复制 {Path.GetFileName(source)}", doneBytes, totalBytes,
                    doneItems, totalItems);
            }
        }
        catch
        {
            // 取消或失败时清理未完成的副本
            try
            {
                if (File.Exists(destination))
                    File.Delete(destination);
            }
            catch
            {
                // 忽略清理失败
            }

            throw;
        }

        try { File.SetLastWriteTime(destination, File.GetLastWriteTime(source)); } catch { }

        doneItems++;
        reporter.Report($"正在复制 {Path.GetFileName(source)}", doneBytes, totalBytes, doneItems,
            totalItems, force: true);
    }

    private void CopyDirectoryWithProgress(string source, string destination,
        ref long doneBytes, ref int doneItems, long totalBytes, int totalItems,
        OperationReporter reporter, byte[] buffer, CancellationToken token)
    {
        WaitIfPaused(token);
        Directory.CreateDirectory(destination);

        foreach (var file in Directory.EnumerateFiles(source))
        {
            CopyFileWithProgress(file, Path.Combine(destination, Path.GetFileName(file)),
                ref doneBytes, ref doneItems, totalBytes, totalItems, reporter, buffer, token);
        }

        foreach (var directory in Directory.EnumerateDirectories(source))
        {
            CopyDirectoryWithProgress(directory, Path.Combine(destination, Path.GetFileName(directory)),
                ref doneBytes, ref doneItems, totalBytes, totalItems, reporter, buffer, token);
        }

        try { Directory.SetLastWriteTime(destination, Directory.GetLastWriteTime(source)); } catch { }
    }

    private void CountDirectory(string path, ref long bytes, ref int items, CancellationToken token)
    {
        WaitIfPaused(token);

        foreach (var file in Directory.EnumerateFiles(path))
        {
            WaitIfPaused(token);
            try { bytes += new FileInfo(file).Length; } catch { }
            items++;
        }

        foreach (var directory in Directory.EnumerateDirectories(path))
            CountDirectory(directory, ref bytes, ref items, token);
    }

    [RelayCommand]
    private void CancelDelete() => IsDeletePromptVisible = false;

    [RelayCommand(CanExecute = nameof(CanRename))]
    private void Rename()
    {
        var entry = SelectedEntries.FirstOrDefault();
        if (entry is null)
            return;

        _renameEntry = entry;
        RenameText = entry.Name;
        IsRenamePromptVisible = true;
    }

    [RelayCommand]
    private async Task ConfirmRename()
    {
        var entry = _renameEntry;
        var newName = RenameText.Trim();
        IsRenamePromptVisible = false;

        if (entry is null || newName.Length == 0 || string.Equals(newName, entry.Name, StringComparison.Ordinal))
            return;

        if (!IsValidFileName(newName))
        {
            UserMessage?.Invoke("文件名包含无效字符，或不能以空格、句点结尾。");
            return;
        }

        try
        {
            var destination = Path.Combine(_currentPath, newName);
            if (entry.IsDirectory)
                Directory.Move(entry.Path, destination);
            else
                File.Move(entry.Path, destination);

            _selectedPaths.Remove(entry.Path);
            await LoadDirectoryAsync(FileListChangeKind.Navigation);
        }
        catch (Exception ex)
        {
            Log.Error($"重命名失败：{entry.Path}", ex);
            UserMessage?.Invoke("重命名失败，目标名称可能已存在或没有权限。");
        }
    }

    private static bool IsValidFileName(string name)
    {
        if (name is "." or "..")
            return false;

        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return false;

        return !name.EndsWith(' ') && !name.EndsWith('.');
    }

    [RelayCommand]
    private void CancelRename() => IsRenamePromptVisible = false;

    [RelayCommand(CanExecute = nameof(CanOpenSelected))]
    private async Task OpenSelected()
    {
        var entry = SelectedEntries.FirstOrDefault();
        if (entry is not null)
            await OpenAsync(entry);
    }

    private bool CanOpenSelected() => _entries.Any(e => e.IsSelected);

    /// <summary>用系统属性对话框显示当前选中项（无选中时显示当前文件夹）的属性。</summary>
    [RelayCommand(CanExecute = nameof(CanShowProperties))]
    private void ShowProperties()
    {
        var target = SelectedEntries.FirstOrDefault()?.Path ?? _currentPath;

        try
        {
            Process.Start(new ProcessStartInfo(target)
            {
                UseShellExecute = true,
                Verb = "properties",
            });
        }
        catch (Exception ex)
        {
            Log.Error($"打开属性失败：{target}", ex);
        }
    }

    private bool CanShowProperties() => IsRealDrive;

    /// <summary>是否有勾选项（跨目录保留，供顶部「取消」按钮判断可见性）。</summary>
    public bool HasSelection => _selectedPaths.Count > 0;

    /// <summary>当前目录是否有勾选项（供复制到桌面 / 系统位置 / U 盘按钮判断可用性）。</summary>
    public bool HasCurrentSelection => _entries.Any(e => e.IsSelected);

    /// <summary>当前目录勾选数量。</summary>
    public int CurrentSelectionCount => _entries.Count(e => e.IsSelected);

    /// <summary>批量复制操作区的提示文字。</summary>
    public string SelectionSummaryText => CurrentSelectionCount == 0
        ? "勾选项目后可批量复制"
        : $"已勾选 {CurrentSelectionCount} 项";

    private bool CanModify() => IsRealDrive && !IsOperationInProgress && !IsConflictPromptVisible;

    private bool CanCopyOrCut() =>
        IsRealDrive && !IsOperationInProgress && !IsConflictPromptVisible && _entries.Any(e => e.IsSelected);

    private bool CanPaste() => IsRealDrive && !IsOperationInProgress && !IsConflictPromptVisible;

    private bool _lastTransferHadFailures;

    private bool CanRename() =>
        IsRealDrive && !IsOperationInProgress && !IsConflictPromptVisible && _entries.Count(e => e.IsSelected) == 1;

    private void RaiseCommandStates()
    {
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(HasCurrentSelection));
        OnPropertyChanged(nameof(CurrentSelectionCount));
        OnPropertyChanged(nameof(SelectionSummaryText));

        CopyCommand.NotifyCanExecuteChanged();
        CutCommand.NotifyCanExecuteChanged();
        AddSelectionToPendingCopiesCommand.NotifyCanExecuteChanged();
        PasteCommand.NotifyCanExecuteChanged();
        DeleteCommand.NotifyCanExecuteChanged();
        RenameCommand.NotifyCanExecuteChanged();
        NewFolderCommand.NotifyCanExecuteChanged();
        OpenSelectedCommand.NotifyCanExecuteChanged();
        ShowPropertiesCommand.NotifyCanExecuteChanged();
    }

    private static bool IsSameOrChild(string candidate, string parent)
    {
        var normalizedParent = parent.TrimEnd(Path.DirectorySeparatorChar);
        var normalizedCandidate = candidate.TrimEnd(Path.DirectorySeparatorChar);

        return string.Equals(normalizedCandidate, normalizedParent, StringComparison.OrdinalIgnoreCase)
            || normalizedCandidate.StartsWith(normalizedParent + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>目标目录中生成不冲突的名称：name、name (2)、name (3)……</summary>
    private static string UniqueDestination(string directory, string name, bool isDirectory)
    {
        var stem = isDirectory ? name : Path.GetFileNameWithoutExtension(name);
        var extension = isDirectory ? string.Empty : Path.GetExtension(name);

        var candidate = Path.Combine(directory, name);
        var index = 1;

        while (File.Exists(candidate) || Directory.Exists(candidate))
            candidate = Path.Combine(directory, $"{stem} ({++index}){extension}");

        return candidate;
    }

    // ---------- 删除到回收站 ----------

    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOERRORUI = 0x0400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileOpStruct
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        public int fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref ShFileOpStruct operation);

    private static void Recycle(IEnumerable<string> paths)
    {
        // 路径列表要求双 null 结尾
        var from = string.Join('\0', paths) + "\0\0";
        var operation = new ShFileOpStruct
        {
            wFunc = FO_DELETE,
            pFrom = from,
            fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI,
        };

        var result = SHFileOperation(ref operation);
        if (result != 0)
            throw new IOException($"删除到回收站失败（错误码 0x{result:X}）");
    }

    // ---------- 排序 / 分组 ----------

    /// <summary>点击表头：同一列切换升降序，换列时从升序开始。</summary>
    [RelayCommand]
    private void SortBy(string? column)
    {
        if (!Enum.TryParse<FileSortColumn>(column, out var target))
            return;

        if (SortColumn == target)
        {
            SortDescending = !SortDescending;
            Rebuild(FileListChangeKind.SortDirection);
        }
        else
        {
            SortColumn = target;
            SortDescending = false;
            Rebuild(FileListChangeKind.SortColumn);
        }
    }

    [RelayCommand]
    private void SortAscending()
    {
        if (!SortDescending)
            return;

        SortDescending = false;
        Rebuild(FileListChangeKind.SortDirection);
    }

    [RelayCommand]
    private void SortDescendingOrder()
    {
        if (SortDescending)
            return;

        SortDescending = true;
        Rebuild(FileListChangeKind.SortDirection);
    }

    /// <summary>菜单「查看 → 分组依据」。</summary>
    [RelayCommand]
    private void SetGroupBy(string? option)
    {
        if (Enum.TryParse<FileGroupBy>(option, out var target))
            GroupBy = target;
    }

    /// <summary>折叠/展开单个分组：扁平列表里靠重建行来实现，窗口按这里的状态只给受影响的行做动画。</summary>
    public (string Key, bool Expanding)? LastGroupToggle { get; private set; }

    public void ToggleGroup(string key)
    {
        if (!_collapsedGroups.Add(key))
            _collapsedGroups.Remove(key);

        LastGroupToggle = (key, !_collapsedGroups.Contains(key));
        Rebuild(FileListChangeKind.GroupToggle);
    }

    [RelayCommand]
    private void ExpandAllGroups()
    {
        if (GroupBy == FileGroupBy.None)
            return;

        _collapsedGroups.Clear();
        LastGroupToggle = null;
        Rebuild(FileListChangeKind.GroupToggle);
    }

    [RelayCommand]
    private void CollapseAllGroups()
    {
        if (GroupBy == FileGroupBy.None)
            return;

        foreach (var group in Items.OfType<FileGroupRow>())
            _collapsedGroups.Add(group.Key);

        LastGroupToggle = null;
        Rebuild(FileListChangeKind.GroupToggle);
    }

    private void Rebuild(FileListChangeKind kind)
    {
        _displayEntries.Clear();

        // 先在局部集合里拼装好再整体赋值：大目录下避免几百上千次集合变更通知
        var items = new ObservableCollection<FileListItem>();

        if (GroupBy == FileGroupBy.None)
        {
            foreach (var entry in SortedEntries(_entries))
            {
                items.Add(entry);
                _displayEntries.Add(entry);
            }
        }
        else
        {
            foreach (var bucket in BuildGroups())
            {
                var expanded = !_collapsedGroups.Contains(bucket.Key);
                items.Add(new FileGroupRow(bucket.Key, bucket.Title, bucket.Entries.Count)
                {
                    IsExpanded = expanded,
                });

                // 展开的行与标题行放进同一个扁平列表：滚动时逐行虚拟化，大分组也不会一次建完
                foreach (var entry in SortedEntries(bucket.Entries))
                {
                    _displayEntries.Add(entry);

                    if (expanded)
                        items.Add(entry);
                }
            }
        }

        Items = items;

        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(ItemCountText));

        Rebuilt?.Invoke(kind);
    }

    private List<FileEntry> SortedEntries(IReadOnlyCollection<FileEntry> source)
    {
        // 集合表达式参数：直接按源集合数量预分配容量，避免扩容与二次枚举
        List<FileEntry> list = [with(capacity: source.Count), .. source];
        list.Sort(_entryComparer);
        return list;
    }

    private sealed record GroupBucket(string Key, string Title, List<FileEntry> Entries);

    private List<GroupBucket> BuildGroups()
    {
        var buckets = new Dictionary<string, List<FileEntry>>(StringComparer.Ordinal);
        foreach (var entry in _entries)
        {
            var title = GroupTitleOf(entry);
            if (!buckets.TryGetValue(title, out var list))
                buckets[title] = list = [];

            list.Add(entry);
        }

        var order = GroupBy switch
        {
            FileGroupBy.Modified => DateGroupOrder.Where(buckets.ContainsKey),
            FileGroupBy.Size => SizeGroupOrder.Where(buckets.ContainsKey),
            FileGroupBy.Name => buckets.Keys.OrderBy(k => k, StringComparer.CurrentCultureIgnoreCase),
            FileGroupBy.Type => buckets.Keys.OrderBy(k => k == "文件夹" ? string.Empty : k,
                StringComparer.CurrentCultureIgnoreCase),
            _ => buckets.Keys.Order(StringComparer.CurrentCultureIgnoreCase),
        };

        return order.Select(key => new GroupBucket(key, key, buckets[key])).ToList();
    }

    private string GroupTitleOf(FileEntry entry) => GroupBy switch
    {
        FileGroupBy.Name => NameGroupOf(entry.Name),
        FileGroupBy.Modified => DateGroupOf(entry.Modified),
        FileGroupBy.Type => entry.TypeText,
        FileGroupBy.Size => SizeGroupOf(entry),
        _ => string.Empty,
    };

    /// <summary>名称分组：数字归入「0 - 9」，其余取首字符（大写）。</summary>
    private static string NameGroupOf(string name)
    {
        if (name.Length == 0)
            return "#";

        var first = name[0];
        return char.IsDigit(first) ? "0 - 9" : char.ToUpperInvariant(first).ToString();
    }

    private static string DateGroupOf(DateTime modified)
    {
        var today = DateTime.Today;

        if (modified >= today)
            return "今天";
        if (modified >= today.AddDays(-1))
            return "昨天";

        // 周一为一周起点
        var weekStart = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        if (modified >= weekStart)
            return "本周";

        if (modified.Year == today.Year && modified.Month == today.Month)
            return "本月";
        if (modified.Year == today.Year)
            return "今年";

        return "更早";
    }

    private static string SizeGroupOf(FileEntry entry)
    {
        if (entry.IsDirectory)
            return "文件夹";

        return entry.Size switch
        {
            <= 0 => "空",
            < 1_048_576 => "小",
            < 16_777_216 => "中",
            < 134_217_728 => "大",
            _ => "超大",
        };
    }

    /// <summary>文件夹恒在前，同组内按当前列排序；名称作为次级排序键。</summary>
    private int CompareEntries(FileEntry a, FileEntry b)
    {
        if (a.IsDirectory != b.IsDirectory)
            return a.IsDirectory ? -1 : 1;

        var result = SortColumn switch
        {
            FileSortColumn.Modified => a.Modified.CompareTo(b.Modified),
            FileSortColumn.Type => string.Compare(a.TypeText, b.TypeText, StringComparison.CurrentCultureIgnoreCase),
            FileSortColumn.Size => a.Size.CompareTo(b.Size),
            _ => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase),
        };

        // 同值时按名称排序，避免内容看起来随机
        if (result == 0 && SortColumn != FileSortColumn.Name)
            result = string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);

        return SortDescending ? -result : result;
    }

    private string GlyphFor(FileSortColumn column) =>
        SortColumn != column ? string.Empty : SortDescending ? "\uE70D" : "\uE70E";

    partial void OnSortColumnChanged(FileSortColumn value) => RaiseSortIndicators();

    partial void OnIsOperationInProgressChanged(bool value) => RaiseCommandStates();

    partial void OnOperationPercentChanged(double value) => OnPropertyChanged(nameof(OperationPercentText));

    partial void OnIsOperationPausedChanged(bool value) => OnPropertyChanged(nameof(OperationPauseText));

    partial void OnIsOperationIndeterminateChanged(bool value) =>
        OnPropertyChanged(nameof(OperationPercentText));

    partial void OnSortDescendingChanged(bool value) => RaiseSortIndicators();

    partial void OnGroupByChanged(FileGroupBy value)
    {
        RaiseGroupIndicators();
        Rebuild(FileListChangeKind.Grouping);
    }

    private void RaiseSortIndicators()
    {
        OnPropertyChanged(nameof(IsNameSorted));
        OnPropertyChanged(nameof(IsModifiedSorted));
        OnPropertyChanged(nameof(IsTypeSorted));
        OnPropertyChanged(nameof(IsSizeSorted));
        OnPropertyChanged(nameof(IsAscending));
        OnPropertyChanged(nameof(IsDescending));
        OnPropertyChanged(nameof(NameSortGlyph));
        OnPropertyChanged(nameof(ModifiedSortGlyph));
        OnPropertyChanged(nameof(TypeSortGlyph));
        OnPropertyChanged(nameof(SizeSortGlyph));
    }

    private void RaiseGroupIndicators()
    {
        OnPropertyChanged(nameof(IsGroupedByNone));
        OnPropertyChanged(nameof(IsGroupedByName));
        OnPropertyChanged(nameof(IsGroupedByModified));
        OnPropertyChanged(nameof(IsGroupedByType));
        OnPropertyChanged(nameof(IsGroupedBySize));
    }
}
