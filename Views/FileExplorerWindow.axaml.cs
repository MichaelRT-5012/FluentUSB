using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media.Transformation;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentUSB.Models;
using FluentUSB.Services;
using FluentUSB.ViewModels;

namespace FluentUSB.Views;

/// <summary>内建文件浏览器窗口：浏览 U 盘或系统位置，支持文件操作、拖放与批量复制。</summary>
public partial class FileExplorerWindow : Window, IAppearanceHost
{
    private enum ResizeTarget
    {
        None,
        Name,
        Modified,
        Type,
        Size,
    }

    // 菜单浮层展开：从上方 6px 处滑入并淡入
    private static readonly TransformOperations MenuHiddenTransform =
        TransformOperations.Parse("translateY(-6px)");
    private static readonly TransformOperations MenuShownTransform =
        TransformOperations.Parse("translateY(0px)");

    // 列表无专属动画时的常规入场：从下方 8px 滑入
    private static readonly TransformOperations RowHiddenTransform =
        TransformOperations.Parse("translateY(8px)");
    // 升降序切换：从与当前顺序相反的方向滑入，强化"反转"的观感
    private static readonly TransformOperations RowHiddenFromTopTransform =
        TransformOperations.Parse("translateY(-28px)");
    private static readonly TransformOperations RowHiddenFromBottomTransform =
        TransformOperations.Parse("translateY(28px)");
    private static readonly TransformOperations RowShownTransform =
        TransformOperations.Parse("translateY(0px)");
    // 切换文件夹：旧文件向左甩出，新文件从右侧甩入；返回父级时方向相反
    private static readonly TransformOperations RowExitLeftTransform =
        TransformOperations.Parse("translateX(-220px)");
    private static readonly TransformOperations RowHiddenFromRightTransform =
        TransformOperations.Parse("translateX(220px)");
    private static readonly TransformOperations RowExitRightTransform =
        TransformOperations.Parse("translateX(220px)");
    private static readonly TransformOperations RowHiddenFromLeftTransform =
        TransformOperations.Parse("translateX(-220px)");

    private bool _isNavigating;
    private bool _suppressListAnimation;

    // 拖放过程中的文件路径缓存（一次拖放只解析一次）
    private List<string>? _dragFilePaths;

    // 拖入反馈：顶部「当前目录」投放区 + 跟随指针的落点提示 + 接收区域高亮
    private DispatcherTimer? _dropFeedbackHideTimer;
    private bool _dropAffordanceVisible;
    private bool _dropWindowRaised;

    // 拖放悬停事件可能远高于屏幕刷新率，限制落点提示的更新频率
    private readonly Stopwatch _dropAffordanceClock = Stopwatch.StartNew();
    private TimeSpan _lastDropAffordanceUpdate;
    private static readonly TimeSpan DropAffordanceInterval = TimeSpan.FromMilliseconds(16);

    // 最近一次滚动位置：折叠/展开分组会整体换行，用它把视口放回原处
    private Vector _lastScrollOffset;
    private ScrollViewer? _listScrollViewer;

    // 分组展开/收起：防止连点期间重复触发动效与重建
    private bool _groupToggling;

    // 虚拟化列表的行容器要到测量之后才存在，入场动效统一等一次布局完成再取行
    private Action? _afterLayoutAction;
    private bool _afterLayoutHooked;
    private IDisposable? _afterLayoutFallback;

    // 本次展开的条目：容器一生成就先隐藏，等布局后统一错峰落位（避免先闪一帧）
    private HashSet<object>? _pendingReveal;

    // 错峰淡入进行中的行：新动画开始前要把剩下的行补成可见，避免停在透明状态
    private List<Control>? _revealingRows;
    private int _revealedCount;

    // 分组展开：新行从上方 14px 处淡入并落位，比整列表甩入更克制
    private static readonly TransformOperations RowGroupRevealTransform =
        TransformOperations.Parse("translateY(-14px)");

    // ListBox 模板内部的滚动容器（虚拟化与滚动都由它负责），首次访问时缓存
    private ScrollViewer? ListScrollViewer =>
        _listScrollViewer ??= FileList.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();

    // 投放区展开后的高度（0 → 此值，把文件列表整体下推）
    private const double DropZoneExpandedHeight = 64;

    // 取消区展开后的高度（比投放区矮一些，宽度相同）
    private const double CancelZoneExpandedHeight = 42;

    // 「分组依据」二级菜单展开后的高度：5 行 × 34 + 上下留白
    private const double GroupByMenuHeight = 174;

    private readonly FileExplorerViewModel _viewModel;
    private DispatcherTimer? _rowTimer;

    // 缩略图请求跟踪：按行容器记录当前文件，并按文件统计仍在视野中的行数，
    // 行滚出视野或复用给其它文件时取消请求，避免快速滚动把队列塞满旧请求
    private readonly ConditionalWeakTable<Control, FileEntry> _rowThumbnailEntries = new();
    private readonly Dictionary<FileEntry, int> _visibleThumbnailRefs = new();

    // 触屏长按/拖出：窗口级指针跟踪。长按达到阈值后捕获指针，
    // 此时移动开始拖出文件，松手则弹出菜单。
    private DispatcherTimer? _holdTimer;
    private IPointer? _holdPointer;
    private Point _holdStartPoint;
    private Border? _holdRow;
    private FileEntry? _holdEntry;
    private PointerPressedEventArgs? _holdPressed;
    private bool _touchDragArmed;
    private bool _touchDragStarting;

    // 触屏点按候选：按下时记录，抬起时决定选中还是打开（双击）；滑动或拖拽会作废。
    // 不再依赖 Tapped/DoubleTapped，避免指针捕获导致手势事件丢失。
    private IPointer? _tapPointer;
    private FileEntry? _tapEntry;
    private bool _tapIsDouble;

    // 鼠标拖拽：按住行后移动超过阈值才开始拖出
    private PointerPressedEventArgs? _dragPressed;
    private FileEntry? _dragEntry;
    // 单击进入文件夹候选：按下时登记，未开始拖拽且正常抬起时进入该文件夹
    private FileEntry? _singleClickOpenEntry;
    private Point _dragStartPoint;
    private Border? _dropRow;

    // 双击打开：自己按「同一条目 + 系统双击间隔」判定，鼠标与触屏共用，不依赖 Avalonia 的 DoubleTapped。
    // 行在按下阶段会捕获指针，手势识别的目标会在两次点击之间漂移，导致双击事件时有时无。
    private string? _lastPressPath;
    private DateTime _lastPressTime;

    private static readonly TimeSpan DoubleClickInterval =
        TimeSpan.FromMilliseconds(GetDoubleClickTime());

    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    // UIAccess / 管理员进程无法接收资源管理器发来的 OLE 拖放，改用 WM_DROPFILES 兜底
    private const uint WmDropFiles = 0x0233;
    private const uint WmCopyData = 0x004A;
    private const uint WmCopyGlobalData = 0x0049;
    private const uint MsgfltAllow = 1;
    private const int VkShift = 0x10;
    private Win32Properties.CustomWndProcHookCallback? _nativeDropWndProcHook;
    private bool _nativeDropFallbackEnabled;

    [DllImport("user32.dll")]
    private static extern bool ChangeWindowMessageFilterEx(IntPtr hwnd, uint message, uint action, IntPtr changeFilterStruct);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void DragAcceptFiles(IntPtr hwnd, bool fAccept);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint DragQueryFileW(IntPtr hDrop, uint iFile, StringBuilder? lpszFile, uint cch);

    [DllImport("shell32.dll")]
    private static extern void DragFinish(IntPtr hDrop);

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int nVirtKey);

    [DllImport("user32.dll")]
    private static extern bool ScreenToClient(IntPtr hWnd, ref NativePoint lpPoint);

    [DllImport("ole32.dll")]
    private static extern int RevokeDragDrop(IntPtr pDropTargetWindow);

    private ResizeTarget _resizeTarget;
    private double _resizeStartX;
    private double _resizeStartWidth;
    private IPointer? _resizePointer;

    /// <summary>仅供设计器预览使用；运行时请使用带 drive 参数的构造函数。</summary>
    public FileExplorerWindow()
        : this(DemoDriveCatalog.Drive)
    {
    }

    public FileExplorerWindow(UsbDriveInfo drive)
        : this(drive, isSystemLocation: false)
    {
    }

    /// <summary>打开「系统位置」：以指定文件夹为起点浏览本机文件。</summary>
    public FileExplorerWindow(string rootPath)
        : this(CreateSystemDrive(rootPath), isSystemLocation: true)
    {
    }

    private FileExplorerWindow(UsbDriveInfo drive, bool isSystemLocation)
    {
        InitializeComponent();

        // 底色由 BackdropService 统一管理，避免主题切换时被主题资源覆盖
        BackdropService.ApplySurface(this);
        VisualEffectsService.Attach(this);

        _viewModel = new FileExplorerViewModel(drive, isSystemLocation);
        DataContext = _viewModel;
        Title = $"{drive.DisplayName} - FluentUSB";

        // 浮层锚定到菜单栏按钮（放置目标必须显式指定）
        SortPopup.PlacementTarget = SortMenuButton;
        ViewPopup.PlacementTarget = ViewMenuButton;
        RowMenuPopup.PlacementTarget = this;
        PendingPopup.PlacementTarget = PendingButton;

        // 通过点击空白处收起时，同步复位按钮的激活态
        SortPopup.Closed += (_, _) => SortMenuButton.Classes.Set("open", false);
        ViewPopup.Closed += (_, _) => ViewMenuButton.Classes.Set("open", false);
        PendingPopup.Closed += (_, _) => PendingButton.Classes.Set("open", false);

        _viewModel.Rebuilt += OnListRebuilt;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.UserMessage += OnViewModelUserMessage;
        SettingsStore.ThumbnailChanged += OnThumbnailSettingChanged;

        // 触屏长按需要看到被 ScrollViewer 处理掉的移动/抬起，因此在窗口隧道阶段跟踪
        AddHandler(PointerMovedEvent, OnHoldPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, OnHoldPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerCaptureLostEvent, OnHoldPointerCaptureLost, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(ScrollViewer.ScrollChangedEvent, (_, _) =>
        {
            if (ListScrollViewer is { } scroll)
                _lastScrollOffset = scroll.Offset;

            CancelTouchGesture();
        });
        Deactivated += (_, _) =>
        {
            _singleClickOpenEntry = null;
            CancelTouchGesture();
        };

        // 拖入文件：普通模式走 Avalonia 的托管 OLE 拖放通道；
        // 仍处于高完整性（UIAccess 未能降级或管理员运行）时会被 UIPI 拦截 OLE 拖放，改用 WM_DROPFILES 原生通道。
        var useNativeDropFallback = ToastZOrderKeeper.IsHighIntegrity;
        if (!useNativeDropFallback)
        {
            DragDrop.SetAllowDrop(this, true);
            AddHandler(DragDrop.DragEnterEvent, OnDragEnter);
            AddHandler(DragDrop.DragOverEvent, OnDragOver);
            AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
            AddHandler(DragDrop.DropEvent, OnDrop);
        }

        // 拖入反馈：投放区从上方展开（让文件列表下推），并淡入
        DropZoneBand.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(120),
                Easing = new CubicEaseOut(),
            },
            new DoubleTransition
            {
                Property = Layoutable.HeightProperty,
                Duration = TimeSpan.FromMilliseconds(180),
                Easing = new CubicEaseOut(),
            },
        };
        DropFingerHint.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(120),
                Easing = new CubicEaseOut(),
            },
        };
        CancelZoneBand.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(120),
                Easing = new CubicEaseOut(),
            },
            new DoubleTransition
            {
                Property = Layoutable.HeightProperty,
                Duration = TimeSpan.FromMilliseconds(180),
                Easing = new CubicEaseOut(),
            },
        };

        // 窗口显示后才有句柄，此时才能应用原生背景效果
        Opened += (_, _) =>
        {
            BackdropService.Apply(this);
            EnableNativeDropFallback();
        };
        ActualThemeVariantChanged += (_, _) => BackdropService.Apply(this);
        Closed += (_, _) =>
        {
            DisableNativeDropFallback();
            _rowTimer?.Stop();
            _viewModel.CancelConflictPrompt();
            CancelTouchGesture();
            ClearDropHighlight();
            HideDropAffordance(immediate: true);
            _viewModel.Rebuilt -= OnListRebuilt;
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.UserMessage -= OnViewModelUserMessage;
            SettingsStore.ThumbnailChanged -= OnThumbnailSettingChanged;
            _visibleThumbnailRefs.Clear();
            _viewModel.Dispose();
            SortPopup.IsOpen = false;
            ViewPopup.IsOpen = false;
            RowMenuPopup.IsOpen = false;
            PendingPopup.IsOpen = false;
        };
    }

    public Border? SurfaceHost => Surface;

    public string RootPath => _viewModel.Drive.RootPath;

    private static UsbDriveInfo CreateSystemDrive(string rootPath)
    {
        var fullPath = Path.GetFullPath(rootPath);
        var name = Path.GetFileName(fullPath.TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

        if (string.IsNullOrWhiteSpace(name))
            name = fullPath;

        return new UsbDriveInfo("SYS", fullPath, name, string.Empty, 0, 0);
    }

    /// <summary>卷标/文件系统/容量变化后同步窗口标题与文件列表。</summary>
    public void UpdateDriveInfo(UsbDriveInfo drive)
    {
        Title = $"{drive.DisplayName} - FluentUSB";
        _viewModel.UpdateDriveInfo(drive);
    }

    // ---------- 文件行交互 ----------

    private void OnRowPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border { DataContext: FileEntry entry } row)
            return;

        var point = e.GetCurrentPoint(this);

        // 右键：先选中该行，再弹出右键菜单
        if (point.Properties.IsRightButtonPressed)
        {
            _lastPressPath = null;
            _singleClickOpenEntry = null;

            if (!entry.IsSelected)
                _viewModel.SelectEntry(entry, ctrl: false, shift: false);

            RowMenuPopup.IsOpen = true;
            e.Handled = true;
            return;
        }

        if (!point.Properties.IsLeftButtonPressed)
            return;

        // 复选框自己处理点击，不参与行选中/长按/拖拽
        if (IsFromCheckBox(e.Source))
        {
            _lastPressPath = null;
            _singleClickOpenEntry = null;
            return;
        }

        // 触屏：按下只登记点按候选，抬起时再决定选中还是打开；
        // 滑动会作废候选，长按交给下面的计时器处理。
        if (e.Pointer.Type == PointerType.Touch)
        {
            _tapPointer = e.Pointer;
            _tapEntry = entry;
            _tapIsDouble = RememberPress(entry, e);
            StartTouchHold(row, entry, e);
            return;
        }

        // 鼠标/触控笔：按下阶段判定双击，第二次按下直接打开
        if (RememberPress(entry, e))
        {
            // 打开期间不进入拖拽，也避免第三次点击继续累加判定
            _lastPressPath = null;
            _dragPressed = null;
            _dragEntry = null;
            _singleClickOpenEntry = null;

            if (!entry.IsSelected)
                _viewModel.SelectEntry(entry, ctrl: false, shift: false);

            e.Handled = true;
            _ = OpenEntryAsync(entry);
            return;
        }

        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        _viewModel.SelectEntry(entry, ctrl: ctrl, shift: shift);
        _singleClickOpenEntry = entry.IsDirectory
            && !ctrl && !shift
            && SettingsStore.Current.OpenFoldersWithSingleClick
            ? entry
            : null;

        // 鼠标：记录起点并捕获指针，移动超过阈值后开始拖拽
        _dragPressed = e;
        _dragEntry = entry;
        _dragStartPoint = e.GetPosition(this);
        e.Pointer.Capture(row);

        e.Handled = true;
    }

    /// <summary>
    /// 记录本次按下，并返回它是否构成双击：平台报告的第二次点击，
    /// 或对同一条目在系统双击间隔内再次按下。鼠标与触屏共用。
    /// </summary>
    private bool RememberPress(FileEntry entry, PointerPressedEventArgs e)
    {
        var now = DateTime.UtcNow;
        var isDouble = e.ClickCount == 2
            || (string.Equals(_lastPressPath, entry.Path, StringComparison.OrdinalIgnoreCase)
                && now - _lastPressTime <= DoubleClickInterval);

        _lastPressPath = entry.Path;
        _lastPressTime = now;
        return isDouble;
    }

    private async void OnRowPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragPressed is null)
            return;

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _dragPressed = null;
            _dragEntry = null;
            return;
        }

        var current = e.GetPosition(this);
        if (Math.Abs(current.X - _dragStartPoint.X) <= 6
            && Math.Abs(current.Y - _dragStartPoint.Y) <= 6)
            return;

        var pressed = _dragPressed;
        var entry = _dragEntry;
        _dragPressed = null;
        _dragEntry = null;
        _singleClickOpenEntry = null;

        // 拖出过一次后，紧接着的按下不再算作双击
        _lastPressPath = null;

        if (entry is not null)
            await BeginDragAsync(pressed, entry);
    }

    private void OnRowPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        var singleClickEntry = _singleClickOpenEntry;
        _singleClickOpenEntry = null;
        _dragPressed = null;
        _dragEntry = null;
        e.Pointer.Capture(null);
        CancelTouchGesture();

        if (singleClickEntry is not null
            && e.InitialPressMouseButton == MouseButton.Left)
        {
            _lastPressPath = null;
            _ = OpenEntryAsync(singleClickEntry);
        }
    }

    private void OnRowPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _dragPressed = null;
        _dragEntry = null;
        _singleClickOpenEntry = null;
        CancelTouchGesture();
    }

    // ---------- 拖出到资源管理器 / 拖入窗口 ----------

    private async Task BeginDragAsync(PointerPressedEventArgs pressed, FileEntry entry)
    {
        if (_viewModel.IsDemoDrive)
            return;

        // 鼠标与触屏都允许拖出；触屏由长按就绪后开始
        if (pressed.Pointer.Type is not (PointerType.Mouse or PointerType.Touch))
            return;

        var provider = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (provider is null)
            return;

        if (!entry.IsSelected)
            _viewModel.SelectEntry(entry, ctrl: false, shift: false);

        var data = new DataTransfer();
        var dragPaths = _viewModel.GetDragPaths(entry);

        foreach (var path in dragPaths)
        {
            try
            {
                var isDirectory = Directory.Exists(path);
                IStorageItem? storage = isDirectory
                    ? await provider.TryGetFolderFromPathAsync(path)
                    : await provider.TryGetFileFromPathAsync(path);

                if (storage is not null)
                    data.Add(DataTransferItem.CreateFile(storage));
            }
            catch
            {
                // 单个条目无法转换时跳过
            }
        }

        if (data.Items.Count == 0)
            return;

        // 触屏长按后手指早已按下，Windows 模拟的鼠标左键按下在按下瞬间就已发出；
        // Avalonia 12.2.1 的 DoDragDropAsync 对触屏会等待一个未来的 WM_LBUTTONDOWN 才启动 OLE 拖拽，
        // 此时永远等不到，导致松手直接取消。换成合成鼠标指针可让它直接启动原生 OLE 拖拽。
        var isTouch = pressed.Pointer.Type == PointerType.Touch;
        var trigger = pressed;
        if (isTouch)
        {
            trigger = new PointerPressedEventArgs(
                this,
                SyntheticMousePointer,
                this,
                pressed.GetPosition(this),
                pressed.Timestamp,
                new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonPressed),
                KeyModifiers.None);
        }

        // OLE 拖拽接管指针前释放本地捕获
        pressed.Pointer.Capture(null);

        DragGhostWindow? ghost = null;
        CancellationTokenSource? ghostCts = null;

        try
        {
            // OLE 拖拽本身不提供拖拽预览；先显示跟随指针的卡片，避免拖出后手底下没有反馈
            ghost = await ShowDragGhostAsync(entry, dragPaths, pressed, isTouch);
            if (ghost is not null)
                ghostCts = StartDragGhostFollow(ghost, isTouch);

            await DragDrop.DoDragDropAsync(trigger, data,
                DragDropEffects.Copy | DragDropEffects.Move);
        }
        catch
        {
            // 拖拽被取消时忽略
        }
        finally
        {
            ghostCts?.Cancel();
            ghostCts?.Dispose();
            EndDragGhost(ghost);
        }
    }

    // ---------- 拖出预览：跟随指针的卡片 ----------

    /// <summary>创建并显示拖出预览卡片，等首帧渲染完成后再返回，避免 OLE 拖拽模态循环期间画不出来。</summary>
    private async Task<DragGhostWindow?> ShowDragGhostAsync(
        FileEntry entry, IReadOnlyList<string> paths, PointerPressedEventArgs pressed, bool isTouch)
    {
        try
        {
            var ghost = new DragGhostWindow();
            ghost.Configure(entry.Name, entry.IconGlyph, entry.IsDirectory, paths.Count);

            // 先用按下位置换算屏幕坐标预热位置，后续由后台线程按系统光标位置实时跟随
            var start = this.PointToScreen(pressed.GetPosition(this));
            ghost.Position = isTouch
                ? new PixelPoint(start.X + 20, start.Y - 72)
                : new PixelPoint(start.X + 14, start.Y + 18);

            ghost.Show();

            // 让布局与首帧渲染先跑完，再开始阻塞 UI 线程的 OLE 拖拽
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            await Task.Delay(24);

            ApplyDragGhostStyles(ghost);
            return ghost;
        }
        catch (Exception ex)
        {
            Log.Error("显示拖出预览卡片失败", ex);
            return null;
        }
    }

    /// <summary>把卡片窗口设为穿透命中测试、不抢焦点且置顶。</summary>
    private static void ApplyDragGhostStyles(DragGhostWindow ghost)
    {
        try
        {
            if (ghost.TryGetPlatformHandle() is not { } handle || handle.Handle == IntPtr.Zero)
                return;

            var hwnd = handle.Handle;
            var exStyle = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
            exStyle |= WsExTransparent | WsExToolWindow | WsExNoActivate;
            SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(exStyle));

            SetWindowPos(hwnd, HwndTopmost, 0, 0, 0, 0,
                SwpNoMove | SwpNoSize | SwpNoActivate | SwpShowWindow | SwpAsyncWindowPos);
        }
        catch (Exception ex)
        {
            Log.Error("设置拖出预览窗口样式失败", ex);
        }
    }

    /// <summary>
    /// OLE 拖拽会在 UI 线程跑模态循环，DispatcherTimer 不会触发；
    /// 用后台线程轮询系统光标位置并通过 SetWindowPos 移动卡片窗口。
    /// </summary>
    private static CancellationTokenSource StartDragGhostFollow(DragGhostWindow ghost, bool isTouch)
    {
        var cts = new CancellationTokenSource();
        var token = cts.Token;

        if (ghost.TryGetPlatformHandle() is not { } handle || handle.Handle == IntPtr.Zero)
            return cts;

        var hwnd = handle.Handle;
        var scale = ghost.RenderScaling > 0 ? ghost.RenderScaling : 1;

        // 触屏时卡片放在手指上方，避免被手指挡住；鼠标则放在指针右下方
        var offsetX = (int)Math.Round((isTouch ? 20 : 14) * scale);
        var offsetY = isTouch
            ? -(int)Math.Round(ghost.Bounds.Height * scale + 14 * scale)
            : (int)Math.Round(18 * scale);

        var thread = new Thread(() =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (GetCursorPos(out var cursor))
                    {
                        SetWindowPos(hwnd, HwndTopmost,
                            cursor.X + offsetX, cursor.Y + offsetY, 0, 0,
                            SwpNoSize | SwpNoActivate | SwpAsyncWindowPos);
                    }
                }
                catch
                {
                    // 拖拽结束时窗口可能已关闭，忽略移动失败
                }

                if (token.WaitHandle.WaitOne(8))
                    break;
            }
        })
        {
            IsBackground = true,
            Name = "FluentUSB 拖出预览跟随",
        };
        thread.Start();

        return cts;
    }

    private void EndDragGhost(DragGhostWindow? ghost)
    {
        if (ghost is null)
            return;

        try
        {
            if (Dispatcher.UIThread.CheckAccess())
                ghost.Close();
            else
                Dispatcher.UIThread.Post(ghost.Close);
        }
        catch (Exception ex)
        {
            Log.Error("关闭拖出预览卡片失败", ex);
        }
    }

    /// <summary>
    /// 仅用于触发 Avalonia 直接启动原生 OLE 拖拽的合成鼠标指针，不参与实际输入路由。
    /// </summary>
    private static readonly Pointer SyntheticMousePointer =
        new(Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true);

    // ---------- 一键复制到桌面 / 系统位置 / U 盘 ----------

    private async void OnCopyToDesktopClick(object? sender, RoutedEventArgs e) =>
        await CopySelectionToAsync(
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));

    // 本次运行内记住用户上次选择的复制目标
    private static string? _lastCopyTargetDirectory;

    private async void OnCopyToChosenLocationClick(object? sender, RoutedEventArgs e)
    {
        var path = await PickCopyTargetDirectoryAsync();
        if (path is not null)
            await CopySelectionToAsync(path);
    }

    private async Task<string?> PickCopyTargetDirectoryAsync()
    {
        var provider = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (provider is null)
            return null;

        // 优先用本次运行上次选择的位置，其次用主窗口打开位置，最后退回桌面
        var startPath = _lastCopyTargetDirectory;
        if (string.IsNullOrWhiteSpace(startPath) || !Directory.Exists(startPath))
            startPath = SettingsStore.Current.SystemLocationPath;
        if (string.IsNullOrWhiteSpace(startPath) || !Directory.Exists(startPath))
            startPath = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

        IStorageFolder? startFolder = null;
        if (!string.IsNullOrWhiteSpace(startPath) && Directory.Exists(startPath))
        {
            try
            {
                startFolder = await provider.TryGetFolderFromPathAsync(new Uri(startPath));
            }
            catch (Exception ex)
            {
                Log.Error("解析复制目标起始目录失败", ex);
            }
        }

        IReadOnlyList<IStorageFolder> folders;
        try
        {
            folders = await provider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "选择复制目标文件夹",
                AllowMultiple = false,
                SuggestedStartLocation = startFolder,
            });
        }
        catch (Exception ex)
        {
            Log.Error("选择复制目标文件夹失败", ex);
            return null;
        }

        if (folders.Count == 0)
            return null;

        var path = folders[0].TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path))
            return null;

        _lastCopyTargetDirectory = path;
        return path;
    }

    // ---------- 待复制列表（跨文件夹收集后批量复制） ----------

    private void OnPendingCopiesClick(object? sender, RoutedEventArgs e)
    {
        SortPopup.IsOpen = false;
        ViewPopup.IsOpen = false;
        PendingPopup.IsOpen = !PendingPopup.IsOpen;
        PendingButton.Classes.Set("open", PendingPopup.IsOpen);
    }

    private void OnRemovePendingCopyClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: PendingCopyItem item })
            _viewModel.RemovePendingCopyCommand.Execute(item);
    }

    private async void OnCopyPendingToDesktopClick(object? sender, RoutedEventArgs e)
    {
        PendingPopup.IsOpen = false;
        await CopyPendingCopiesToAsync(
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
    }

    private async void OnCopyPendingToChosenLocationClick(object? sender, RoutedEventArgs e)
    {
        PendingPopup.IsOpen = false;
        var path = await PickCopyTargetDirectoryAsync();
        if (path is not null)
            await CopyPendingCopiesToAsync(path);
    }

    private async void OnCopyPendingToUsbClick(object? sender, RoutedEventArgs e)
    {
        PendingPopup.IsOpen = false;
        var app = Application.Current as App;
        var drives = app?.GetConnectedUsbDrives() ?? [];

        if (drives.Count == 0)
        {
            app?.ShowMessage("无法复制", "当前没有可用的 U 盘，请先插入 U 盘。", this);
            return;
        }

        if (drives.Count == 1)
        {
            await CopyPendingCopiesToAsync(drives[0].RootPath);
            return;
        }

        var flyout = new MenuFlyout();
        foreach (var drive in drives)
        {
            var item = new MenuItem { Header = $"{drive.DisplayName} ({drive.DriveLetter})" };
            item.Click += async (_, _) => await CopyPendingCopiesToAsync(drive.RootPath);
            flyout.Items.Add(item);
        }

        flyout.ShowAt(PendingButton);
    }

    private async Task CopyPendingCopiesToAsync(string targetDirectory)
    {
        if (string.IsNullOrWhiteSpace(targetDirectory) || !Directory.Exists(targetDirectory))
        {
            (Application.Current as App)?.ShowMessage(
                "无法复制", $"目标位置不存在：{targetDirectory}", this);
            return;
        }

        var completed = await _viewModel.CopyPendingCopiesToAsync(targetDirectory);
        if (!completed)
            Log.Info($"待复制列表复制未开始或未完成：目标={targetDirectory}");
    }

    private async void OnCopyToUsbClick(object? sender, RoutedEventArgs e)
    {
        var app = Application.Current as App;
        var drives = app?.GetConnectedUsbDrives() ?? [];

        if (drives.Count == 0)
        {
            app?.ShowMessage("无法复制", "当前没有可用的 U 盘，请先插入 U 盘。", this);
            return;
        }

        if (drives.Count == 1)
        {
            await CopySelectionToAsync(drives[0].RootPath);
            return;
        }

        var flyout = new MenuFlyout();
        foreach (var drive in drives)
        {
            var item = new MenuItem { Header = $"{drive.DisplayName} ({drive.DriveLetter})" };
            item.Click += async (_, _) => await CopySelectionToAsync(drive.RootPath);
            flyout.Items.Add(item);
        }

        flyout.ShowAt((Control)sender!);
    }

    private async Task CopySelectionToAsync(string targetDirectory)
    {
        if (string.IsNullOrWhiteSpace(targetDirectory) || !Directory.Exists(targetDirectory))
        {
            (Application.Current as App)?.ShowMessage(
                "无法复制", $"目标位置不存在：{targetDirectory}", this);
            return;
        }

        var started = await _viewModel.CopySelectionToAsync(targetDirectory);
        if (!started)
            Log.Info($"复制未开始：目标={targetDirectory}，未勾选项目或正在执行其它操作");
    }

    // ---------- 原生拖放兜底（UIAccess / 管理员模式） ----------

    private void EnableNativeDropFallback()
    {
        if (_nativeDropFallbackEnabled)
            return;

        if (!ToastZOrderKeeper.IsHighIntegrity)
            return;

        var hwnd = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (hwnd == IntPtr.Zero)
            return;

        _nativeDropFallbackEnabled = true;
        _nativeDropWndProcHook = OnNativeWndProc;
        Win32Properties.AddWndProcHookCallback(this, _nativeDropWndProcHook);

        // Avalonia 的窗口默认注册了 OLE 拖放目标；高完整性进程下 OLE 会被 UIPI 拦截，
        // 资源管理器也就不会退回 WM_DROPFILES。先撤销注册，让资源管理器走原生投放通道。
        var revokeResult = RevokeDragDrop(hwnd);
        Log.Info($"原生拖放：撤销 OLE 拖放注册结果=0x{revokeResult:X8}");

        ChangeWindowMessageFilterEx(hwnd, WmDropFiles, MsgfltAllow, IntPtr.Zero);
        ChangeWindowMessageFilterEx(hwnd, WmCopyData, MsgfltAllow, IntPtr.Zero);
        ChangeWindowMessageFilterEx(hwnd, WmCopyGlobalData, MsgfltAllow, IntPtr.Zero);
        DragAcceptFiles(hwnd, true);
        Log.Info("已启用原生文件拖放（UIA/管理员模式）");
    }

    private void DisableNativeDropFallback()
    {
        if (!_nativeDropFallbackEnabled)
            return;

        _nativeDropFallbackEnabled = false;
        try
        {
            var hwnd = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            if (hwnd != IntPtr.Zero)
                DragAcceptFiles(hwnd, false);

            if (_nativeDropWndProcHook is not null)
            {
                Win32Properties.RemoveWndProcHookCallback(this, _nativeDropWndProcHook);
                _nativeDropWndProcHook = null;
            }
        }
        catch (Exception)
        {
            // 窗口关闭阶段忽略清理异常
        }
    }

    private IntPtr OnNativeWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WmDropFiles)
            return IntPtr.Zero;

        handled = true;
        try
        {
            var paths = ReadNativeDropFiles(wParam);
            DragFinish(wParam);
            if (paths.Count == 0)
            {
                Log.Info("原生拖放：未读到文件路径");
                return IntPtr.Zero;
            }

            var position = GetNativeDropPosition();
            Dispatcher.UIThread.Post(() => HandleNativeFileDrop(paths, position));
        }
        catch (Exception ex)
        {
            Log.Error("原生拖放处理失败", ex);
        }

        return IntPtr.Zero;
    }

    private static List<string> ReadNativeDropFiles(IntPtr hDrop)
    {
        var paths = new List<string>();
        var count = DragQueryFileW(hDrop, 0xFFFFFFFF, null, 0);
        for (uint i = 0; i < count; i++)
        {
            var length = (int)DragQueryFileW(hDrop, i, null, 0);
            if (length <= 0)
                continue;

            var builder = new StringBuilder(length + 1);
            if (DragQueryFileW(hDrop, i, builder, (uint)builder.Capacity) > 0)
                paths.Add(builder.ToString());
        }

        return paths;
    }

    private Point GetNativeDropPosition()
    {
        var hwnd = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (hwnd != IntPtr.Zero && GetCursorPos(out var point) && ScreenToClient(hwnd, ref point))
        {
            var scale = RenderScaling > 0 ? RenderScaling : 1;
            return new Point(point.X / scale, point.Y / scale);
        }

        return new Point(Bounds.Width / 2, Bounds.Height / 2);
    }

    private void HandleNativeFileDrop(List<string> paths, Point position)
    {
        _dragFilePaths = null;
        ClearDropHighlight();
        HideDropAffordance(immediate: true);

        if (IsOverCancelZone(position))
        {
            Log.Info("原生拖放取消：松手在取消区，不复制或移动文件");
            return;
        }

        if (!_viewModel.CanAcceptDrop)
        {
            Log.Info("原生拖放被忽略：当前不可写入（示例盘或正在执行操作）");
            return;
        }

        var (directory, _) = ResolveDropTargetFromClient(position);
        if (IsOverDropZone(position))
            directory = _viewModel.PathText;
        directory ??= _viewModel.PathText;

        var move = (GetKeyState(VkShift) & 0x8000) != 0;
        BringToFront(activate: true);

        Log.Info($"原生拖放落点：目标={directory}，文件数={paths.Count}，移动={move}");
        Log.Info($"原生拖放文件：{string.Join("、", paths.Take(10))}{(paths.Count > 10 ? " …" : string.Empty)}");

        _ = SafeDropAsync(paths, directory, move);
    }

    // ---------- 托管拖放（资源管理器 → 本窗口） ----------

    /// <summary>拖放悬停进入：决定允许的效果，并立刻显示可见的「可以松手」反馈。</summary>
    private void OnDragEnter(object? sender, DragEventArgs e)
    {
        _dragFilePaths = null;
        var paths = GetDragFilePaths(e);
        var canDrop = paths.Count > 0 && _viewModel.CanAcceptDrop;

        Log.Info($"拖放进入：文件 {paths.Count} 个，可写入={_viewModel.CanAcceptDrop}");

        if (!canDrop)
        {
            e.DragEffects = DragDropEffects.None;
            HideDropAffordance();
            return;
        }

        var position = e.GetPosition(this);
        // 悬停在取消区时不接受投放，松开也不会复制/移动
        e.DragEffects = IsOverCancelZone(position)
            ? DragDropEffects.None
            : DragDropEffects.Copy | DragDropEffects.Move;

        // 只在本次拖放头一次进入时抬升窗口，避免子元素切换时反复调用
        if (!_dropWindowRaised)
        {
            _dropWindowRaised = true;
            BringToFront(activate: false);
        }

        UpdateDropAffordance(position,
            e.KeyModifiers.HasFlag(KeyModifiers.Shift));
    }

    /// <summary>拖放悬停移动：更新落点高亮、提示文字与跟随指针的小提示。</summary>
    private void OnDragOver(object? sender, DragEventArgs e)
    {
        var paths = GetDragFilePaths(e);
        var canDrop = paths.Count > 0 && _viewModel.CanAcceptDrop;

        if (!canDrop)
        {
            e.DragEffects = DragDropEffects.None;
            ClearDropHighlight();
            HideDropAffordance();
            return;
        }

        var position = e.GetPosition(this);
        e.DragEffects = IsOverCancelZone(position)
            ? DragDropEffects.None
            : DragDropEffects.Copy | DragDropEffects.Move;

        // 高频 DragOver 下限制落点提示的更新频率；落点判定在 OnDrop 里会重新计算
        var now = _dropAffordanceClock.Elapsed;
        if (now - _lastDropAffordanceUpdate < DropAffordanceInterval)
            return;

        _lastDropAffordanceUpdate = now;
        UpdateDropAffordance(position,
            e.KeyModifiers.HasFlag(KeyModifiers.Shift));
    }

    /// <summary>拖放离开：OLE 的 DragLeave 不携带坐标，事件位置仍是离开前的最后一点，
    /// 不能据此判断是否真的离开了窗口；统一延迟收起，若紧接着又收到 Enter/Over 会取消。
    /// </summary>
    private void OnDragLeave(object? sender, DragEventArgs e)
    {
        _dragFilePaths = null;
        ClearDropHighlight();
        HideDropAffordance();

        Log.Info("拖放离开：收起拖入提示");
    }

    /// <summary>放下文件：复制（或移动）到落点目录。</summary>
    private void OnDrop(object? sender, DragEventArgs e)
    {
        var paths = GetDragFilePaths(e);
        var position = e.GetPosition(this);
        var overCancel = IsOverCancelZone(position);
        _dragFilePaths = null;
        ClearDropHighlight();
        HideDropAffordance(immediate: true);

        if (overCancel)
        {
            Log.Info("拖放取消：松手在取消区，不复制或移动文件");
            e.DragEffects = DragDropEffects.None;
            return;
        }

        if (!_viewModel.CanAcceptDrop)
        {
            Log.Info("拖放被忽略：当前不可写入（示例盘或正在执行操作）");
            e.DragEffects = DragDropEffects.None;
            return;
        }

        if (paths.Count == 0)
        {
            Log.Info("拖放被忽略：未读到文件路径");
            e.DragEffects = DragDropEffects.None;
            return;
        }

        var (directory, _) = ResolveDropTargetFromClient(position);
        if (IsOverDropZone(position))
            directory = _viewModel.PathText;
        directory ??= _viewModel.PathText;

        // 资源管理器里按住 Shift 表示移动，默认复制
        var move = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        e.DragEffects = move ? DragDropEffects.Move : DragDropEffects.Copy;

        // OLE 拖放的来源（资源管理器）一直保持前台，松手后不主动提升层级的话，
        // 本窗口和随后的复制进度浮层会被压在来源窗口后面。
        BringToFront(activate: true);

        Log.Info($"拖放落点：目标={directory}，文件数={paths.Count}，移动={move}");
        Log.Info($"拖放文件：{string.Join("、", paths.Take(10))}{(paths.Count > 10 ? " …" : string.Empty)}");

        _ = SafeDropAsync(paths, directory, move);
    }

    /// <summary>取出拖放中的本地文件路径（一次拖放只解析一次）。</summary>
    private List<string> GetDragFilePaths(DragEventArgs e)
    {
        if (_dragFilePaths is not null)
            return _dragFilePaths;

        var paths = new List<string>();

        try
        {
            var files = e.DataTransfer.TryGetFiles();
            if (files is not null)
            {
                foreach (var file in files)
                {
                    var path = file.TryGetLocalPath();
                    if (!string.IsNullOrEmpty(path))
                        paths.Add(path);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("读取拖放文件失败", ex);
        }

        // 只缓存成功解析到的结果：空结果留待下次事件重试，
        // 避免一次瞬时失败让整次拖放都被判定为「不可放入」
        if (paths.Count > 0)
            _dragFilePaths = paths;

        return paths;
    }

    private async Task SafeDropAsync(List<string> paths, string directory, bool move)
    {
        try
        {
            await _viewModel.DropTransferAsync(paths, directory, move);
        }
        catch (Exception ex)
        {
            Log.Error("拖放复制失败", ex);
        }
    }

    /// <summary>
    /// 拖放目标：按窗口客户区坐标命中文件夹行则进入该文件夹，否则落在当前目录。
    /// 指针不在文件列表区域时返回 (null, null)（由调用方决定是否落到当前目录）。
    /// </summary>
    private (string? Directory, Border? Row) ResolveDropTargetFromClient(Point clientInWindow)
    {
        var position = this.TranslatePoint(clientInWindow, FileList);
        if (!position.HasValue)
            return (_viewModel.PathText, null);

        var p = position.Value;
        if (p.X < 0 || p.Y < 0
            || p.X > FileList.Bounds.Width || p.Y > FileList.Bounds.Height)
            return (null, null);

        if (FileList.InputHitTest(p) is Visual hit)
        {
            foreach (var ancestor in hit.GetSelfAndVisualAncestors())
            {
                if (ancestor is Border border
                    && border.Classes.Contains("FileRow")
                    && border.DataContext is FileEntry { IsDirectory: true } folder)
                    return (folder.Path, border);
            }
        }

        return (_viewModel.PathText, null);
    }

    private void SetDropHighlightRow(Border? row)
    {
        if (ReferenceEquals(_dropRow, row))
            return;

        _dropRow?.Classes.Set("dropTarget", false);
        _dropRow = row;
        _dropRow?.Classes.Set("dropTarget", true);
    }

    private void ClearDropHighlight()
    {
        _dropRow?.Classes.Set("dropTarget", false);
        _dropRow = null;
    }

    /// <summary>
    /// 更新拖入反馈：顶部「当前目录」投放区、落点高亮与跟随指针的小提示。
    /// 触屏没有光标箭头变化，这层反馈是判断「拖上了」和「会放到哪」的唯一依据。
    /// </summary>
    private void UpdateDropAffordance(Point position, bool move)
    {
        EnsureDropAffordanceVisible();

        var overCancel = IsOverCancelZone(position);
        var overZone = !overCancel && IsOverDropZone(position);
        var (directory, row) = ResolveDropTargetFromClient(position);

        // 投放区优先级最高：整条区域都落在当前目录，不受下方文件夹行影响
        if (overCancel)
        {
            directory = null;
            row = null;
        }
        else if (overZone)
        {
            directory = _viewModel.PathText;
            row = null;
        }

        var targetName = TargetDisplayName(directory ?? _viewModel.PathText);
        var currentName = TargetDisplayName(_viewModel.PathText);
        var action = move ? "移动" : "复制";

        DropZoneBand.Classes.Set("active", overZone);
        CancelZoneSurface.Classes.Set("active", overCancel);
        DropZoneHighlight.IsVisible = !overCancel && !overZone && directory is not null;
        SetDropHighlightRow(row);

        DropZoneTitle.Text = overZone
            ? $"松开以{action}到「{currentName}」中"
            : $"拖动到此处以{action}到「{currentName}」中";
        DropZoneSubtitle.Text = _viewModel.PathText;

        CancelZoneTitle.Text = overCancel
            ? "松开以取消本次操作"
            : "拖动到此处松开以取消";
        DropFingerHint.Classes.Set("cancel", overCancel);
        DropFingerText.Text = overCancel ? "松开以取消" : $"{action}到「{targetName}」";
        MoveDropFingerHint(position);
    }

    /// <summary>指针是否位于顶部「当前目录」投放区内。</summary>
    private bool IsOverDropZone(Point position)
    {
        var point = this.TranslatePoint(position, DropZoneBand);
        return point is { } p
            && p.X >= 0 && p.Y >= 0
            && p.X <= DropZoneBand.Bounds.Width
            && p.Y <= DropZoneBand.Bounds.Height;
    }

    /// <summary>指针是否位于投放区下方的取消区内。</summary>
    private bool IsOverCancelZone(Point position)
    {
        var point = this.TranslatePoint(position, CancelZoneSurface);
        return point is { } p
            && p.X >= 0 && p.Y >= 0
            && p.X <= CancelZoneSurface.Bounds.Width
            && p.Y <= CancelZoneSurface.Bounds.Height;
    }

    private void EnsureDropAffordanceVisible()
    {
        _dropFeedbackHideTimer?.Stop();
        _dropFeedbackHideTimer = null;

        if (_dropAffordanceVisible)
            return;

        _dropAffordanceVisible = true;

        // 先把高度展开、透明度归零，再在布局完成后淡入：
        // 投放区从上方撑开，文件列表被整体下推，半透明底色下面不会压住任何内容
        DropZoneBand.Height = DropZoneExpandedHeight;
        CancelZoneBand.Height = CancelZoneExpandedHeight;
        DropZoneBand.Opacity = 0;
        CancelZoneBand.Opacity = 0;
        DropFingerHint.Opacity = 0;

        // 先让元素完成一次布局再改透明度，淡入才能稳定触发
        Dispatcher.UIThread.Post(() =>
        {
            if (!_dropAffordanceVisible)
                return;

            DropZoneBand.Opacity = 1;
            CancelZoneBand.Opacity = 1;
            DropFingerHint.Opacity = 1;
        }, DispatcherPriority.Render);
    }

    private void HideDropAffordance(bool immediate = false)
    {
        _dropFeedbackHideTimer?.Stop();
        _dropFeedbackHideTimer = null;
        DropZoneHighlight.IsVisible = false;
        DropZoneBand.Classes.Set("active", false);
        CancelZoneSurface.Classes.Set("active", false);
        DropFingerHint.Classes.Set("cancel", false);

        if (immediate)
        {
            _dropAffordanceVisible = false;
            _dropWindowRaised = false;
            DropZoneBand.Height = 0;
            CancelZoneBand.Height = 0;
            DropZoneBand.Opacity = 0;
            CancelZoneBand.Opacity = 0;
            DropFingerHint.Opacity = 0;
            return;
        }

        // 延迟收起：跨子元素时 Avalonia 会派发成对的 Leave/Enter，立即隐藏会闪烁
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(140) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            _dropAffordanceVisible = false;
            _dropWindowRaised = false;
            DropZoneBand.Height = 0;
            CancelZoneBand.Height = 0;
            DropZoneBand.Opacity = 0;
            CancelZoneBand.Opacity = 0;
            DropFingerHint.Opacity = 0;
        };
        _dropFeedbackHideTimer = timer;
        timer.Start();
    }

    private void MoveDropFingerHint(Point position)
    {
        var width = DropFingerHint.Bounds.Width > 0 ? DropFingerHint.Bounds.Width : 200;
        var height = DropFingerHint.Bounds.Height > 0 ? DropFingerHint.Bounds.Height : 28;

        // 默认放在指针右上方，靠近窗口边缘时自动避让
        var x = position.X + 18;
        var y = position.Y - height - 14;

        if (y < 8)
            y = position.Y + 24;

        var maxX = Math.Max(8, Bounds.Width - width - 8);
        var maxY = Math.Max(8, Bounds.Height - height - 8);

        Canvas.SetLeft(DropFingerHint, Math.Clamp(x, 8, maxX));
        Canvas.SetTop(DropFingerHint, Math.Clamp(y, 8, maxY));
    }

    private string TargetDisplayName(string directory)
    {
        var trimmed = directory.TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var root = _viewModel.Drive.RootPath.TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (string.Equals(trimmed, root, StringComparison.OrdinalIgnoreCase))
            return _viewModel.DriveName;

        var name = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(name) ? trimmed : name;
    }

    // ---------- Win32：拖放期间提升窗口层级 ----------

    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;
    private const uint SwpAsyncWindowPos = 0x4000;

    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x00000020;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;

    private static readonly IntPtr HwndTop = IntPtr.Zero;
    private static readonly IntPtr HwndTopmost = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    private static IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex) =>
        IntPtr.Size == 8
            ? GetWindowLongPtr64(hWnd, nIndex)
            : new IntPtr(GetWindowLong32(hWnd, nIndex));

    private static IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong) =>
        IntPtr.Size == 8
            ? SetWindowLongPtr64(hWnd, nIndex, dwNewLong)
            : new IntPtr(SetWindowLong32(hWnd, nIndex, dwNewLong.ToInt32()));

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
        int x, int y, int cx, int cy, uint uFlags);

    /// <summary>
    /// 把窗口提到 z 序最前。拖入过程中不抢焦点，只抬升层级；
    /// 松手后再尝试取得前台焦点，保证复制进度浮层不会被来源窗口压住。
    /// </summary>
    private void BringToFront(bool activate)
    {
        try
        {
            if (TryGetPlatformHandle() is not { } handle || handle.Handle == IntPtr.Zero)
                return;

            SetWindowPos(handle.Handle, HwndTop, 0, 0, 0, 0,
                SwpNoMove | SwpNoSize | SwpNoActivate);

            if (activate && !SetForegroundWindow(handle.Handle))
                Log.Info("拖放结束后窗口未能取得前台焦点，已仅提升层级");
        }
        catch (Exception ex)
        {
            Log.Error("提升文件浏览器窗口层级失败", ex);
        }
    }

    /// <summary>
    /// 触摸按下：先等待长按阈值。达到阈值后高亮并捕获指针，
    /// 此时移动会拖出文件，松手则弹出菜单；未达到阈值前移动超过 14px 视为滑动。
    /// </summary>
    private void StartTouchHold(Border row, FileEntry entry, PointerPressedEventArgs e)
    {
        CancelTouchGesture();

        _holdRow = row;
        _holdEntry = entry;
        _holdPressed = e;
        _holdPointer = e.Pointer;
        _holdStartPoint = e.GetPosition(this);

        // 阈值不宜过长：Windows 对触屏默认的「按住」右键手势约 500ms，太长会与拖拽准备冲突
        _holdTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _holdTimer.Tick += (_, _) => ArmTouchDrag();
        _holdTimer.Start();
    }

    private void ArmTouchDrag()
    {
        _holdTimer?.Stop();
        _holdTimer = null;

        if (_holdRow is null || _holdEntry is null || _holdPointer is null)
            return;

        _touchDragArmed = true;
        _holdRow.Classes.Add("dragReady");
        _holdPointer.Capture(_holdRow);

        if (!_holdEntry.IsSelected)
            _viewModel.SelectEntry(_holdEntry, ctrl: false, shift: false);
    }

    private async Task StartTouchDragAsync()
    {
        if (_touchDragStarting)
            return;

        _touchDragStarting = true;

        // 拖出开始：本次手势不再算点按/双击
        _tapPointer = null;
        _tapEntry = null;
        _tapIsDouble = false;
        _lastPressPath = null;

        var pressed = _holdPressed;
        var entry = _holdEntry;
        CancelTouchGesture();

        try
        {
            if (pressed is not null && entry is not null)
                await BeginDragAsync(pressed, entry);
        }
        finally
        {
            _touchDragStarting = false;
        }
    }

    private void OpenRowMenuFromHold()
    {
        _lastPressPath = null;

        var entry = _holdEntry;
        CancelTouchGesture();

        if (entry is null)
            return;

        if (!entry.IsSelected)
            _viewModel.SelectEntry(entry, ctrl: false, shift: false);

        RowMenuPopup.IsOpen = true;
    }

    private void OnHoldPointerMoved(object? sender, PointerEventArgs e)
    {
        var point = e.GetPosition(this);

        // 点按候选：位移超过阈值即视为滑动并作废，不依赖长按跟踪是否还有效
        if (ReferenceEquals(e.Pointer, _tapPointer)
            && (Math.Abs(point.X - _holdStartPoint.X) > 14
                || Math.Abs(point.Y - _holdStartPoint.Y) > 14))
        {
            _tapPointer = null;
            _tapEntry = null;
            _tapIsDouble = false;
            _lastPressPath = null;
        }

        if (_touchDragStarting
            || !ReferenceEquals(e.Pointer, _holdPointer)
            || (_holdTimer is null && !_touchDragArmed))
            return;

        var dx = Math.Abs(point.X - _holdStartPoint.X);
        var dy = Math.Abs(point.Y - _holdStartPoint.Y);

        if (_touchDragArmed)
        {
            if (dx > 12 || dy > 12)
                _ = StartTouchDragAsync();
            return;
        }

        if (dx > 14 || dy > 14)
            CancelTouchGesture();
    }

    private void OnHoldPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_touchDragStarting || e.Pointer.Type != PointerType.Touch)
            return;

        // 点按候选与长按跟踪互相独立：即使长按跟踪因指针捕获变化被取消，
        // 只要这次按下登记过，抬起时仍按点按处理。
        var isTap = ReferenceEquals(e.Pointer, _tapPointer) && _tapEntry is not null;

        if (!isTap && !ReferenceEquals(e.Pointer, _holdPointer))
            return;

        var tapEntry = _tapEntry;
        var isDoubleTap = _tapIsDouble;

        _tapPointer = null;
        _tapEntry = null;
        _tapIsDouble = false;

        // 长按已就绪：松手弹菜单（菜单顺带处理选中）
        if (_touchDragArmed)
        {
            OpenRowMenuFromHold();
            return;
        }

        CancelTouchGesture();

        if (tapEntry is null)
            return;

        // 双击：同一条目在系统双击间隔内第二次抬起，打开
        if (isDoubleTap)
        {
            _lastPressPath = null;

            if (!tapEntry.IsSelected)
                _viewModel.SelectEntry(tapEntry, ctrl: false, shift: false);

            _ = OpenEntryAsync(tapEntry);
            return;
        }

        if (!tapEntry.IsSelected)
            _viewModel.SelectEntry(tapEntry, ctrl: false, shift: false);

        // 开启「单击进入文件夹」时，触屏点按文件夹同样直接进入
        if (tapEntry.IsDirectory && SettingsStore.Current.OpenFoldersWithSingleClick)
        {
            _lastPressPath = null;
            _ = OpenEntryAsync(tapEntry);
        }
    }

    private void OnHoldPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_touchDragStarting || !ReferenceEquals(e.Pointer, _holdPointer))
            return;

        CancelTouchGesture();
    }

    /// <summary>打开文件或进入文件夹（鼠标与触屏双击共用）。</summary>
    private async Task OpenEntryAsync(FileEntry entry)
    {
        if (entry.IsDirectory)
        {
            await NavigateAnimatedAsync(reverse: false, () => _viewModel.OpenAsync(entry));
            return;
        }

        await _viewModel.OpenAsync(entry);
    }

    private static bool IsFromCheckBox(object? source) =>
        source is Visual visual
        && visual.FindAncestorOfType<CheckBox>(includeSelf: true) is not null;

    private void CancelTouchGesture()
    {
        _holdTimer?.Stop();
        _holdTimer = null;

        var row = _holdRow;
        var pointer = _holdPointer;
        var wasArmed = _touchDragArmed;

        _holdRow = null;
        _holdEntry = null;
        _holdPressed = null;
        _holdPointer = null;
        _touchDragArmed = false;

        row?.Classes.Remove("dragReady");

        if (wasArmed)
            pointer?.Capture(null);
    }

    // 复选框点选：确保源状态与勾选框一致，再同步跨目录勾选集合
    private void OnRowCheckClick(object? sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { DataContext: FileEntry entry } check)
            entry.IsSelected = check.IsChecked == true;

        _viewModel.NotifySelectionChanged();
    }

    // 上一级 / 后退：方向与进入子文件夹相反
    private async void OnGoUpClick(object? sender, RoutedEventArgs e)
    {
        if (!_viewModel.CanGoUp)
            return;

        await NavigateAnimatedAsync(reverse: true, () => _viewModel.TryGoUpAsync());
    }

    private async void OnGoBackClick(object? sender, RoutedEventArgs e)
    {
        if (!_viewModel.CanGoBack)
            return;

        await NavigateAnimatedAsync(reverse: true, () => _viewModel.TryGoBackAsync());
    }

    /// <summary>
    /// 目录切换动画：当前文件快速甩出，约 40ms 后新内容以反向甩入。
    /// reverse 为 true 时方向相反（返回父级 / 后退）。
    /// </summary>
    private async Task NavigateAnimatedAsync(bool reverse, Func<Task> navigate)
    {
        if (_isNavigating)
            return;

        _isNavigating = true;
        var handoffToEnterAnimation = false;

        try
        {
            var exitTransform = reverse ? RowExitRightTransform : RowExitLeftTransform;
            var enterTransform = reverse ? RowHiddenFromLeftTransform : RowHiddenFromRightTransform;

            // 双击/点击后立刻开始甩出，不等它播完
            StartRowsExit(GetListRows(), exitTransform);

            // 甩出刚开始就把新内容甩进来，衔接更紧凑
            await Task.Delay(40);

            FileList.Opacity = 0;
            _suppressListAnimation = true;
            // 目录在后台读取，读完后再把列表整体换掉；期间界面照常响应
            await navigate();

            handoffToEnterAnimation = true;
            Dispatcher.UIThread.Post(() =>
            {
                _suppressListAnimation = false;
                FileList.Opacity = 1;
                AnimateRows(GetListRows(), enterTransform, 140, 3, new CubicEaseOut());
            }, DispatcherPriority.Background);
        }
        catch (Exception ex)
        {
            Log.Error("切换目录动画失败", ex);
        }
        finally
        {
            // 读取失败时列表不能一直保持在隐藏状态
            if (!handoffToEnterAnimation)
            {
                _suppressListAnimation = false;
                FileList.Opacity = 1;
            }

            _isNavigating = false;
        }
    }

    // 单次动效最多处理这么多行：大目录下逐行动画要创建大量过渡与定时器，收益却几乎为零
    private const int MaxAnimatedRows = 160;

    private void StartRowsExit(IReadOnlyList<Control> rows, TransformOperations exitTransform)
    {
        if (rows.Count == 0 || rows.Count > MaxAnimatedRows)
            return;

        const int staggerMs = 2;
        const int durationMs = 100;

        try
        {
            _rowTimer?.Stop();

            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                var delay = Math.Min(i, 16) * staggerMs;

                DispatcherTimer.RunOnce(() =>
                {
                    // 甩出：越走越快（加速）
                    row.Transitions = CreateRowTransitions(durationMs, new CubicEaseIn());
                    row.Opacity = 0;
                    row.RenderTransform = exitTransform;
                }, TimeSpan.FromMilliseconds(delay));
            }
        }
        catch
        {
            // 动画失败时直接切换
        }
    }

    // 点击列表空白处取消选择；右键空白处弹出菜单（点在滚动条、行或按钮上时忽略）
    private void OnListBackgroundPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Visual visual)
        {
            var ancestors = visual.GetSelfAndVisualAncestors();
            if (ancestors.OfType<ScrollBar>().Any()
                || ancestors.OfType<Button>().Any()
                || ancestors.OfType<CheckBox>().Any()
                || ancestors.Any(v => v is Border border && border.Classes.Contains("FileRow")))
                return;
        }

        var point = e.GetCurrentPoint(this);

        if (point.Properties.IsRightButtonPressed)
        {
            _viewModel.ClearVisibleSelection();
            RowMenuPopup.IsOpen = true;
            e.Handled = true;
            return;
        }

        if (point.Properties.IsLeftButtonPressed)
            _viewModel.ClearVisibleSelection();

        _lastPressPath = null;
    }

    // ---------- 键盘快捷键 ----------

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (_viewModel.IsConflictPromptVisible)
        {
            if (e.Key == Key.Enter)
            {
                _viewModel.ConfirmConflictsCommand.Execute(null);
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                _viewModel.CancelConflictsCommand.Execute(null);
                e.Handled = true;
            }

            return;
        }

        if (_viewModel.IsRenamePromptVisible)
        {
            if (e.Key == Key.Enter)
            {
                _viewModel.ConfirmRenameCommand.Execute(null);
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                _viewModel.CancelRenameCommand.Execute(null);
                e.Handled = true;
            }

            return;
        }

        if (_viewModel.IsDeletePromptVisible)
        {
            if (e.Key == Key.Escape)
            {
                _viewModel.CancelDeleteCommand.Execute(null);
                e.Handled = true;
            }

            return;
        }

        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);

        switch (e.Key)
        {
            case Key.Delete when _viewModel.DeleteCommand.CanExecute(null):
                _viewModel.DeleteCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.F2 when _viewModel.RenameCommand.CanExecute(null):
                _viewModel.RenameCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.A when ctrl:
                _viewModel.SelectAllCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.C when ctrl && _viewModel.CopyCommand.CanExecute(null):
                _viewModel.CopyCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.X when ctrl && _viewModel.CutCommand.CanExecute(null):
                _viewModel.CutCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.V when ctrl && _viewModel.PasteCommand.CanExecute(null):
                _viewModel.PasteCommand.Execute(null);
                e.Handled = true;
                break;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(FileExplorerViewModel.IsRenamePromptVisible)
            || !_viewModel.IsRenamePromptVisible)
            return;

        // 浮层出现后聚焦输入框并全选文件名
        Dispatcher.UIThread.Post(() =>
        {
            RenameBox.Focus();
            RenameBox.SelectAll();
        }, DispatcherPriority.Background);
    }

    // ---------- 顶部菜单 ----------

    private async void OnEjectClick(object? sender, RoutedEventArgs e)
    {
        if (Application.Current is App app)
            await app.EjectDriveAsync(_viewModel.Drive, this);
    }

    private void OnSortMenuClick(object? sender, RoutedEventArgs e)
    {
        ViewPopup.IsOpen = false;
        PendingPopup.IsOpen = false;
        SortPopup.IsOpen = !SortPopup.IsOpen;
        SortMenuButton.Classes.Set("open", SortPopup.IsOpen);
    }

    private void OnViewMenuClick(object? sender, RoutedEventArgs e)
    {
        SortPopup.IsOpen = false;
        PendingPopup.IsOpen = false;
        ViewPopup.IsOpen = !ViewPopup.IsOpen;
        ViewMenuButton.Classes.Set("open", ViewPopup.IsOpen);
    }

    // 点了具体菜单项后收起浮层
    private void OnMenuActionClick(object? sender, RoutedEventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            SortPopup.IsOpen = false;
            ViewPopup.IsOpen = false;
            RowMenuPopup.IsOpen = false;
            PendingPopup.IsOpen = false;
            SortMenuButton.Classes.Set("open", false);
            ViewMenuButton.Classes.Set("open", false);
        }, DispatcherPriority.Background);
    }

    // 「分组依据」二级菜单：高度与透明度平滑展开/收起
    private void OnGroupByRowClick(object? sender, RoutedEventArgs e)
    {
        var expanded = GroupBySection.Height < 1;
        GroupBySection.Height = expanded ? GroupByMenuHeight : 0;
        GroupBySection.Opacity = expanded ? 1 : 0;
        GroupByChevron.Classes.Set("expanded", expanded);
    }

    private void OnMenuPopupOpened(object? sender, EventArgs e)
    {
        if (sender is Popup { Child: Border card })
            PlayMenuOpenAnimation(card);
    }

    private static void PlayMenuOpenAnimation(Border card)
    {
        try
        {
            card.Transitions = null;
            card.Opacity = 0;
            card.RenderTransform = MenuHiddenTransform;

            Dispatcher.UIThread.Post(() =>
            {
                var easing = new CubicEaseOut();
                card.Transitions = new Transitions
                {
                    new DoubleTransition
                    {
                        Property = Visual.OpacityProperty,
                        Duration = TimeSpan.FromMilliseconds(140),
                        Easing = easing,
                    },
                    new TransformOperationsTransition
                    {
                        Property = Visual.RenderTransformProperty,
                        Duration = TimeSpan.FromMilliseconds(180),
                        Easing = easing,
                    },
                };

                card.Opacity = 1;
                card.RenderTransform = MenuShownTransform;
            }, DispatcherPriority.Render);
        }
        catch
        {
            card.Opacity = 1;
            card.RenderTransform = MenuShownTransform;
        }
    }

    // ---------- 列表动画 ----------

    // 剪贴板被占用这类提示用自动关闭的小窗，不打断后续操作
    private void OnViewModelUserMessage(string message)
    {
        var window = new MessageWindow("提示", message, TimeSpan.FromSeconds(3.5));
        window.Show(this);
    }

    private void OnListRebuilt(FileListChangeKind kind)
    {
        // 列表重建后旧行已失效，取消尚未触发的长按/拖出
        CancelTouchGesture();

        // 初始加载不需要入场动画
        if (kind == FileListChangeKind.Initial)
            return;

        // 折叠/展开分组：只换行，不重播整列表动画；展开时让新增行轻推淡入
        if (kind == FileListChangeKind.GroupToggle)
        {
            var toggle = _viewModel.LastGroupToggle;

            // 先在容器生成阶段就把要落位的行藏起来（见 OnRowDataContextChanged），
            // 否则它们会先完整绘制一帧再开始动画，看起来就是「先闪一下」
            _pendingReveal = toggle is { Expanding: true } expanding
                ? CollectGroupMembers(expanding.Key)
                : null;

            Dispatcher.UIThread.Post(() =>
            {
                if (ListScrollViewer is { } scroll)
                    scroll.Offset = _lastScrollOffset;

                if (toggle is { Expanding: true } expanding)
                {
                    // 等布局把新行实体化后再进场，否则取不到容器
                    RunAfterNextLayout(() => AnimateGroupExpansion(expanding.Key));
                }
                else if (toggle is null
                         && _viewModel.Items.OfType<FileGroupRow>().Any(group => group.IsExpanded))
                {
                    // 展开全部：没有具体分组可定位，用整列表的轻量错峰淡入
                    PlayListAnimation();
                }
            }, DispatcherPriority.Background);
            return;
        }

        _pendingReveal = null;

        // 文件夹切换自带甩入动画，跳过通用入场
        if (_suppressListAnimation)
        {
            _suppressListAnimation = false;
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (kind == FileListChangeKind.SortDirection)
                PlayDirectionAnimation();
            else
                PlayListAnimation();
        }, DispatcherPriority.Background);
    }

    // 升降序切换：从当前方向的反方向滑入，直观体现"反序"
    private void PlayDirectionAnimation()
    {
        var hidden = _viewModel.SortDescending
            ? RowHiddenFromTopTransform
            : RowHiddenFromBottomTransform;

        AnimateRows(GetListRows(), hidden, 220, 10);
    }

    private void PlayListAnimation() =>
        AnimateRows(GetListRows(), RowHiddenTransform, 180, 12);

    // 只收集有限数量的行：大目录下逐行扫描整棵视觉树的开销远大于动效收益
    private List<Control> GetListRows() =>
        FileList.GetVisualDescendants()
            .OfType<Control>()
            .Where(IsAnimatedRow)
            .Take(MaxAnimatedRows + 1)
            .ToList();

    /// <summary>让指定行走同一套淡入 + 位移动画，按行错峰。</summary>
    private void AnimateRows(IReadOnlyList<Control> rows, TransformOperations hidden,
        int durationMs, int staggerMs, Easing? easing = null)
    {
        try
        {
            if (rows.Count == 0)
                return;

            // 行数过多时直接显示，不逐行动画：避免一次性创建成百上千个过渡与回调
            if (rows.Count > MaxAnimatedRows)
            {
                foreach (var row in rows)
                {
                    row.Transitions = null;
                    row.Opacity = 1;
                    row.RenderTransform = RowShownTransform;
                }

                return;
            }

            _rowTimer?.Stop();
            FinishPendingReveal();

            foreach (var row in rows)
            {
                row.Transitions = null;
                row.Opacity = 0;
                row.RenderTransform = hidden;
            }

            var index = 0;
            _revealingRows = [.. rows];
            _revealedCount = 0;

            var timer = new DispatcherTimer(DispatcherPriority.Send)
            {
                Interval = TimeSpan.FromMilliseconds(staggerMs),
            };

            timer.Tick += (_, _) =>
            {
                if (index >= rows.Count)
                {
                    timer.Stop();
                    _revealingRows = null;
                    _revealedCount = 0;
                    return;
                }

                var row = rows[index++];
                _revealedCount = index;
                row.Transitions = CreateRowTransitions(durationMs, easing);
                row.Opacity = 1;
                row.RenderTransform = RowShownTransform;
            };

            _rowTimer = timer;
            timer.Start();
        }
        catch
        {
            // 动画失败时直接显示，不影响功能
            _revealingRows = null;
            _revealedCount = 0;
            foreach (var row in rows)
            {
                row.Opacity = 1;
                row.RenderTransform = RowShownTransform;
            }
        }
    }

    /// <summary>
    /// 新动画开始前，把上一次还没轮到显示的行直接显示出来，
    /// 否则共享的错峰定时器被停掉后，那些行会一直停在透明状态。
    /// </summary>
    private void FinishPendingReveal()
    {
        var rows = _revealingRows;
        _revealingRows = null;

        if (rows is null)
            return;

        for (var i = _revealedCount; i < rows.Count; i++)
        {
            var row = rows[i];
            row.Transitions = null;
            row.Opacity = 1;
            row.RenderTransform = RowShownTransform;
        }

        _revealedCount = 0;
    }

    // 虚拟化列表可能复用容器：清掉上一次动画留下的透明度/位移，避免新行一出现就不可见或偏移
    private void OnRowDataContextChanged(object? sender, EventArgs e)
    {
        if (sender is not Control control)
            return;

        control.Transitions = null;

        // 只为真正生成出来的文件行请求缩略图，未滚动到的行不会进入队列
        if (control.DataContext is FileEntry entry)
            TrackRowThumbnail(control, entry);
        else if (_rowThumbnailEntries.TryGetValue(control, out var previous))
            ReleaseRowThumbnail(control, previous);

        // 本次展开新增的行：容器一生成就保持隐藏，等布局完成后再错峰落位
        if (_pendingReveal is { } pending
            && control.DataContext is { } data
            && pending.Contains(data))
        {
            control.Opacity = 0;
            control.RenderTransform = RowGroupRevealTransform;
            return;
        }

        control.Opacity = 1;
        control.RenderTransform = RowShownTransform;
    }

    private void OnRowAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is Control { DataContext: FileEntry entry } control)
            TrackRowThumbnail(control, entry);
    }

    private void OnRowDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is Control control
            && _rowThumbnailEntries.TryGetValue(control, out var entry))
        {
            ReleaseRowThumbnail(control, entry);
        }
    }

    private void TrackRowThumbnail(Control control, FileEntry entry)
    {
        if (_rowThumbnailEntries.TryGetValue(control, out var previous))
        {
            if (ReferenceEquals(previous, entry))
            {
                // 重新开启缩略图或行重新挂载：仍然尝试请求（由 VM 去重）
                _viewModel.RequestThumbnail(entry);
                return;
            }

            ReleaseRowThumbnail(control, previous);
        }

        _rowThumbnailEntries.Remove(control);
        _rowThumbnailEntries.Add(control, entry);

        _visibleThumbnailRefs.TryGetValue(entry, out var count);
        _visibleThumbnailRefs[entry] = count + 1;
        _viewModel.RequestThumbnail(entry);
    }

    private void ReleaseRowThumbnail(Control control, FileEntry entry)
    {
        _rowThumbnailEntries.Remove(control);

        if (!_visibleThumbnailRefs.TryGetValue(entry, out var count))
            return;

        if (count <= 1)
        {
            _visibleThumbnailRefs.Remove(entry);
            _viewModel.CancelThumbnail(entry);
        }
        else
        {
            _visibleThumbnailRefs[entry] = count - 1;
        }
    }

    /// <summary>设置页切换缩略图开关：关闭时清空，重新开启时只为当前已生成的行补请求。</summary>
    private void OnThumbnailSettingChanged()
    {
        _viewModel.OnThumbnailSettingChanged();
        if (!SettingsStore.Current.ShowFileThumbnails)
            return;

        foreach (var control in this.GetVisualDescendants())
        {
            if (control is Border { DataContext: FileEntry entry } border
                && border.Classes.Contains("FileRow"))
            {
                TrackRowThumbnail(border, entry);
            }
        }
    }

    private static bool IsAnimatedRow(Control control) =>
        (control is Border border && border.Classes.Contains("FileRow"))
        || (control is Button button && button.Classes.Contains("GroupHeader"));

    private static Transitions CreateRowTransitions(int durationMs, Easing? easing = null)
    {
        easing ??= new CubicEaseOut();
        return new Transitions
        {
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(durationMs),
                Easing = easing,
            },
            new TransformOperationsTransition
            {
                Property = Visual.RenderTransformProperty,
                Duration = TimeSpan.FromMilliseconds(durationMs),
                Easing = easing,
            },
        };
    }

    /// <summary>
    /// 等下一次布局完成后再执行。虚拟化列表的行容器是测量阶段才创建的，
    /// 立刻取行会得到空集合（表现为「没有动画」），所以统一等一次布局。
    /// </summary>
    private void RunAfterNextLayout(Action action)
    {
        _afterLayoutAction = action;

        // 布局迟迟不来时兜底执行，避免行停在隐藏状态
        _afterLayoutFallback?.Dispose();
        _afterLayoutFallback = DispatcherTimer.RunOnce(RunAfterLayoutAction,
            TimeSpan.FromMilliseconds(250));

        if (_afterLayoutHooked)
            return;

        _afterLayoutHooked = true;
        FileList.LayoutUpdated += OnFileListLayoutUpdated;
        FileList.InvalidateMeasure();
    }

    private void OnFileListLayoutUpdated(object? sender, EventArgs e)
    {
        if (_afterLayoutHooked)
        {
            _afterLayoutHooked = false;
            FileList.LayoutUpdated -= OnFileListLayoutUpdated;
        }

        RunAfterLayoutAction();
    }

    private void RunAfterLayoutAction()
    {
        _afterLayoutFallback?.Dispose();
        _afterLayoutFallback = null;

        var action = _afterLayoutAction;
        _afterLayoutAction = null;

        action?.Invoke();
    }

    // 分组展开：只让该组当前实体化的行错峰淡入，其余行保持不动
    private void AnimateGroupExpansion(string key)
    {
        var rows = GetGroupHitRows(key);

        // 标记只用一轮：之后再滚出来的行按常规复位为可见
        _pendingReveal = null;

        if (rows.Count == 0)
            return;

        // 大分组自动压缩错峰间隔，整段入场稳定在半秒左右，不会越拖越久
        var stagger = Math.Clamp(600 / rows.Count, 6, 20);
        AnimateRows(rows, RowGroupRevealTransform, 220, stagger);
    }

    /// <summary>取某个分组的全部条目（不含标题行），按列表顺序，数量封顶。</summary>
    private HashSet<object> CollectGroupMembers(string key)
    {
        var members = new HashSet<object>();
        var collecting = false;

        foreach (var item in _viewModel.Items)
        {
            if (item is FileGroupRow group)
            {
                collecting = group.Key == key;
                continue;
            }

            if (!collecting)
                continue;

            if (members.Count >= MaxAnimatedRows)
                break;

            members.Add(item);
        }

        return members;
    }

    /// <summary>
    /// 取某个分组当前已实体化的行。虚拟化下只有可视区域内的行存在，
    /// 正好也是需要做动效的那部分；按纵向位置排序以得到由上到下的错峰。
    /// </summary>
    private List<Control> GetGroupHitRows(string key)
    {
        var members = CollectGroupMembers(key);
        if (members.Count == 0)
            return [];

        return FileList.GetVisualDescendants()
            .OfType<Control>()
            .Where(IsAnimatedRow)
            .Where(control => control.DataContext is { } data && members.Contains(data))
            .OrderBy(control => control.TranslatePoint(default, FileList)?.Y ?? 0)
            .ToList();
    }

    // 分组收起：先让该组可见行向上收拢淡出，再重建列表
    private async void OnGroupHeaderClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: FileGroupRow row } || _groupToggling)
            return;

        _groupToggling = true;

        try
        {
            if (row.IsExpanded)
            {
                // 箭头立即转向，行随后再淡出，点击反馈不延迟
                row.IsExpanded = false;

                var rows = GetGroupHitRows(row.Key);
                if (rows.Count > 0)
                {
                    AnimateRowsOut(rows);
                    await Task.Delay(165);
                }
            }
            else
            {
                // 展开也先转箭头，行等重建实体化后再错峰落位
                row.IsExpanded = true;
            }

            _viewModel.ToggleGroup(row.Key);
        }
        finally
        {
            _groupToggling = false;
        }
    }

    // 收起动效：逐行加速上移并淡出（与展开的落位方向对应）
    private void AnimateRowsOut(IReadOnlyList<Control> rows)
    {
        try
        {
            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                var delay = Math.Min(i, 8) * 8;

                DispatcherTimer.RunOnce(() =>
                {
                    row.Transitions = CreateRowTransitions(150, new CubicEaseIn());
                    row.Opacity = 0;
                    row.RenderTransform = RowGroupRevealTransform;
                }, TimeSpan.FromMilliseconds(delay));
            }
        }
        catch
        {
            // 动画失败时直接进入重建，不影响功能
        }
    }

    // ---------- 表头列宽拖拽 ----------

    // 按住表头列边界开始拖拽（列宽由 ViewModel 提供，表头与文件行同步变化）
    private void OnGripPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control grip || DataContext is not FileExplorerViewModel)
            return;

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        _resizeTarget = (grip.Tag as string) switch
        {
            "Name" => ResizeTarget.Name,
            "Modified" => ResizeTarget.Modified,
            "Type" => ResizeTarget.Type,
            "Size" => ResizeTarget.Size,
            _ => ResizeTarget.None,
        };

        if (_resizeTarget == ResizeTarget.None)
            return;

        _resizeStartX = e.GetPosition(this).X;
        _resizeStartWidth = HeaderGrid.ColumnDefinitions[ColumnIndex(_resizeTarget)].ActualWidth;
        _resizePointer = e.Pointer;

        e.Pointer.Capture(grip);
        e.Handled = true;
    }

    private void OnGripMoved(object? sender, PointerEventArgs e)
    {
        if (_resizeTarget == ResizeTarget.None || DataContext is not FileExplorerViewModel vm)
            return;

        var width = Math.Max(MinColumnWidth(_resizeTarget),
            _resizeStartWidth + e.GetPosition(this).X - _resizeStartX);

        switch (_resizeTarget)
        {
            case ResizeTarget.Name:
                vm.NameColumnWidth = new GridLength(width);
                break;
            case ResizeTarget.Modified:
                vm.ModifiedColumnWidth = new GridLength(width);
                break;
            case ResizeTarget.Type:
                vm.TypeColumnWidth = new GridLength(width);
                break;
            case ResizeTarget.Size:
                vm.SizeColumnWidth = new GridLength(width);
                break;
        }

        e.Handled = true;
    }

    private void OnGripReleased(object? sender, PointerReleasedEventArgs e)
    {
        EndColumnResize();
        e.Handled = true;
    }

    private void OnGripCaptureLost(object? sender, PointerCaptureLostEventArgs e) => EndColumnResize();

    private void EndColumnResize()
    {
        var pointer = _resizePointer;
        _resizePointer = null;
        _resizeTarget = ResizeTarget.None;
        // 先清空字段再释放捕获，避免 CaptureLost 回调重入
        pointer?.Capture(null);
    }

    private static int ColumnIndex(ResizeTarget target) => target switch
    {
        ResizeTarget.Name => 0,
        ResizeTarget.Modified => 1,
        ResizeTarget.Type => 2,
        _ => 3,
    };

    // 每列的最小宽度，避免拖到看不见列名
    private static double MinColumnWidth(ResizeTarget target) => target switch
    {
        ResizeTarget.Name => 120,
        ResizeTarget.Modified => 90,
        ResizeTarget.Type => 80,
        _ => 70,
    };
}
