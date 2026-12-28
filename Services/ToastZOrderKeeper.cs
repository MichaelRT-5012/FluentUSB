using System;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Threading;
using FluentUSB.Models;

namespace FluentUSB.Services;

/// <summary>
/// 统一管理提示弹窗的窗口层级（普通窗口 / 普通置顶 / UIA 置顶），
/// 并按「置顶保持」设置重新抢占层级。
/// </summary>
internal sealed class ToastZOrderKeeper : IDisposable
{
    private const int TokenUIAccess = 26;
    private const int TokenElevation = 20;
    private const uint TokenQuery = 0x0008;

    private const uint EventSystemForeground = 0x0003;
    private const uint EventObjectReorder = 0x8004;
    private const uint WineventOutofcontext = 0x0000;
    private const uint WineventSkipownprocess = 0x0002;

    private const uint SwpNosize = 0x0001;
    private const uint SwpNomove = 0x0002;
    private const uint SwpNoactivate = 0x0010;
    private const uint SwpNoownerzorder = 0x0200;
    private static readonly IntPtr HwndTopmost = new(-1);

    private static readonly Lazy<bool> UiaToken = new(() => HasTokenFlag(TokenUIAccess));
    private static readonly Lazy<bool> ElevatedToken = new(() => HasTokenFlag(TokenElevation));
    private static int _uiaStateLogged;

    private readonly Window _window;
    private DispatcherTimer? _intervalTimer;
    private DispatcherTimer? _debounceTimer;
    private WinEventDelegate? _foregroundDelegate;
    private WinEventDelegate? _reorderDelegate;
    private IntPtr _foregroundHook;
    private IntPtr _reorderHook;
    private IntPtr _hwnd;
    private long _suppressUntil;
    private bool _opened;
    private bool _disposed;

    public ToastZOrderKeeper(Window window)
    {
        _window = window;
        _window.Opened += OnOpened;
        _window.Closed += OnClosed;
        SettingsStore.ZOrderChanged += OnSettingsChanged;
        ApplySettings();
    }

    /// <summary>当前进程是否真正持有 UIAccess 令牌。</summary>
    public static bool HasUIAccessToken => UiaToken.Value;

    /// <summary>当前进程是否以管理员身份运行（高完整性级别）。</summary>
    public static bool IsProcessElevated => ElevatedToken.Value;

    /// <summary>当前进程是否处于高完整性级别（UIAccess 副本默认会是高完整性）。</summary>
    public static bool IsHighIntegrity => UiaAccessService.IsHighIntegrity;

    private void OnOpened(object? sender, EventArgs e)
    {
        _opened = true;
        _hwnd = _window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        ApplySettings();
    }

    private void OnClosed(object? sender, EventArgs e) => Dispose();

    private void OnSettingsChanged() => ApplySettings();

    private void ApplySettings()
    {
        if (_disposed)
            return;

        var settings = SettingsStore.Current;
        var level = settings.ToastWindowLevel;
        var isTopmost = level != ToastWindowLevel.NormalWindow;

        _window.Topmost = isTopmost;

        StopKeepAlive();

        if (!isTopmost)
            return;

        if (level == ToastWindowLevel.UIAccess)
        {
            var hasToken = HasUIAccessToken;
            if (Interlocked.Exchange(ref _uiaStateLogged, 1) == 0)
            {
                if (hasToken)
                    Log.Info("提示弹窗层级：已获得 UIA 令牌，启用 UIA 置顶");
                else
                    Log.Warn("提示弹窗层级：当前进程没有 UIA 令牌，UIA 置顶将回退为普通置顶（需要签名版并安装到 Program Files 才会获得 UIA 令牌）");
            }
        }

        if (_opened)
        {
            EnsureTopmost();
            StartKeepAlive(settings.TopmostRefreshMode);
        }
    }

    private void StartKeepAlive(TopmostRefreshMode mode)
    {
        switch (mode)
        {
            case TopmostRefreshMode.OnForegroundChange:
                InstallHook(EventSystemForeground, isForeground: true);
                break;

            case TopmostRefreshMode.OnZOrderChange:
                InstallHook(EventObjectReorder, isForeground: false);
                break;

            case TopmostRefreshMode.Interval200ms:
                StartInterval(200);
                break;

            case TopmostRefreshMode.Interval50ms:
                StartInterval(50);
                break;
        }
    }

    private void StartInterval(int milliseconds)
    {
        _intervalTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(milliseconds) };
        _intervalTimer.Tick += (_, _) => EnsureTopmost();
        _intervalTimer.Start();
    }

    private void InstallHook(uint eventType, bool isForeground)
    {
        WinEventDelegate callback;
        if (isForeground)
        {
            _foregroundDelegate = (_, _, hwnd, _, _, _, _) =>
            {
                if (_disposed || !_opened || hwnd == _hwnd || hwnd == IntPtr.Zero)
                    return;

                Dispatcher.UIThread.Post(EnsureTopmost, DispatcherPriority.Background);
            };
            callback = _foregroundDelegate;
        }
        else
        {
            _reorderDelegate = (_, _, hwnd, _, _, _, _) =>
            {
                if (_disposed || !_opened || hwnd == _hwnd || hwnd == IntPtr.Zero)
                    return;

                if (Environment.TickCount64 < _suppressUntil)
                    return;

                // 合并短时间内的多次层级变化，避免风暴式重设
                if (_debounceTimer is null)
                {
                    _debounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
                    _debounceTimer.Tick += (_, _) =>
                    {
                        _debounceTimer?.Stop();
                        EnsureTopmost();
                    };
                }

                _debounceTimer.Stop();
                _debounceTimer.Start();
            };
            callback = _reorderDelegate;
        }

        var hook = SetWinEventHook(
            eventType,
            eventType,
            IntPtr.Zero,
            callback,
            0,
            0,
            WineventOutofcontext | WineventSkipownprocess);

        if (isForeground)
            _foregroundHook = hook;
        else
            _reorderHook = hook;
    }

    private void EnsureTopmost()
    {
        if (_disposed || !_opened || !_window.IsVisible)
            return;

        if (_hwnd == IntPtr.Zero)
            _hwnd = _window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;

        if (_hwnd == IntPtr.Zero)
            return;

        _suppressUntil = Environment.TickCount64 + 150;
        SetWindowPos(
            _hwnd,
            HwndTopmost,
            0,
            0,
            0,
            0,
            SwpNomove | SwpNosize | SwpNoactivate | SwpNoownerzorder);
    }

    private void StopKeepAlive()
    {
        if (_intervalTimer is not null)
        {
            _intervalTimer.Stop();
            _intervalTimer = null;
        }

        if (_debounceTimer is not null)
        {
            _debounceTimer.Stop();
            _debounceTimer = null;
        }

        if (_foregroundHook != IntPtr.Zero)
        {
            UnhookWinEvent(_foregroundHook);
            _foregroundHook = IntPtr.Zero;
        }

        if (_reorderHook != IntPtr.Zero)
        {
            UnhookWinEvent(_reorderHook);
            _reorderHook = IntPtr.Zero;
        }

        _foregroundDelegate = null;
        _reorderDelegate = null;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        SettingsStore.ZOrderChanged -= OnSettingsChanged;
        _window.Opened -= OnOpened;
        _window.Closed -= OnClosed;
        StopKeepAlive();
    }

    private static bool HasTokenFlag(int informationClass)
    {
        if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out var token))
            return false;

        try
        {
            if (!GetTokenInformation(token, informationClass, out int enabled, sizeof(int), out _))
                return false;

            return enabled != 0;
        }
        finally
        {
            CloseHandle(token);
        }
    }

    private delegate void WinEventDelegate(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(
        uint eventMin,
        uint eventMax,
        IntPtr hmodWinEventProc,
        WinEventDelegate lpfnWinEventProc,
        uint idProcess,
        uint idThread,
        uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint uFlags);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(
        IntPtr tokenHandle,
        int tokenInformationClass,
        out int tokenInformation,
        int tokenInformationLength,
        out int returnLength);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
