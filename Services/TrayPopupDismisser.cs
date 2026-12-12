using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Threading;

namespace FluentUSB.Services;

/// <summary>
/// 托盘浮层的外部点击兜底。
/// 正常情况下浮层靠 Deactivated 关闭，但个别场景（例如浮层弹出时前台窗口没有真正切换）
/// 会收不到失焦通知，导致菜单残留。这里在浮层存在期间挂一个低级鼠标钩子，
/// 只要在浮层矩形之外按下鼠标，就直接把浮层关掉。
/// </summary>
internal static class TrayPopupDismisser
{
    private const int WH_MOUSE_LL = 14;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_MBUTTONDOWN = 0x0207;

    private delegate IntPtr LowLevelMouseProc(int code, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point32
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseHookData
    {
        public Point32 Point;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookExW(int idHook, LowLevelMouseProc callback, IntPtr module, uint threadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? moduleName);

    private static readonly List<Window> Popups = [];
    private static LowLevelMouseProc? _callback;
    private static IntPtr _hook;

    /// <summary>开始跟踪一个托盘浮层（窗口关闭后自动停止跟踪）。</summary>
    public static void Track(Window window)
    {
        if (Popups.Contains(window))
            return;

        Popups.Add(window);
        window.Closed += OnPopupClosed;
        EnsureHook();
    }

    private static void OnPopupClosed(object? sender, EventArgs e)
    {
        if (sender is not Window window)
            return;

        window.Closed -= OnPopupClosed;
        Popups.Remove(window);

        if (Popups.Count == 0)
            ReleaseHook();
    }

    private static void EnsureHook()
    {
        if (_hook != IntPtr.Zero || Popups.Count == 0)
            return;

        _callback ??= OnMouseEvent;
        _hook = SetWindowsHookExW(WH_MOUSE_LL, _callback, GetModuleHandleW(null), 0);

        if (_hook == IntPtr.Zero)
            Log.Error($"安装托盘浮层鼠标钩子失败：{Marshal.GetLastWin32Error()}");
    }

    private static void ReleaseHook()
    {
        if (_hook == IntPtr.Zero)
            return;

        UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
    }

    private static IntPtr OnMouseEvent(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && IsButtonDown(wParam))
        {
            var data = Marshal.PtrToStructure<MouseHookData>(lParam);

            // 钩子回调里不做窗口操作，交给 UI 线程处理
            Dispatcher.UIThread.Post(() => ClosePopupsOutside(data.Point.X, data.Point.Y),
                DispatcherPriority.Send);
        }

        return CallNextHookEx(_hook, code, wParam, lParam);
    }

    private static bool IsButtonDown(IntPtr message) =>
        message == WM_LBUTTONDOWN || message == WM_RBUTTONDOWN || message == WM_MBUTTONDOWN;

    private static void ClosePopupsOutside(int x, int y)
    {
        foreach (var popup in Popups.ToArray())
        {
            if (!popup.IsVisible)
                continue;

            if (!IsPointInside(popup, x, y))
                popup.Close();
        }
    }

    private static bool IsPointInside(Window window, int x, int y)
    {
        var scaling = window.RenderScaling;
        var position = window.Position;

        return x >= position.X
            && x < position.X + window.Bounds.Width * scaling
            && y >= position.Y
            && y < position.Y + window.Bounds.Height * scaling;
    }
}
