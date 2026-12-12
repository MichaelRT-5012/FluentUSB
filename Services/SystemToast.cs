using System;
using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace FluentUSB.Services;

/// <summary>
/// 通过系统通知区域发送通知（Shell_NotifyIcon 气泡）。
/// Windows 10/11 会把旧式气泡转换为系统 toast 并收进通知中心，
/// 因此不需要额外注册 AUMID，也不会出现应用自绘窗口。
/// </summary>
internal static class SystemToast
{
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIF_INFO = 0x00000010;
    private const uint NIIF_INFO = 0x00000001;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public int Size;
        public IntPtr Window;
        public uint Id;
        public uint Flags;
        public uint CallbackMessage;
        public IntPtr Icon;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Tip;

        public uint State;
        public uint StateMask;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string Info;

        public uint TimeoutOrVersion;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string InfoTitle;

        public uint InfoFlags;
        public Guid ItemGuid;
        public IntPtr BalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Shell_NotifyIconW(uint message, ref NotifyIconData data);

    /// <summary>用指定托盘图标发送系统通知；失败时返回 false，由调用方回退到应用内提示。</summary>
    public static bool TryShow(TrayIcon trayIcon, string title, string message)
    {
        try
        {
            if (!TryGetTrayIdentity(trayIcon, out var window, out var id))
                return false;

            var data = new NotifyIconData
            {
                Size = Marshal.SizeOf<NotifyIconData>(),
                Window = window,
                Id = id,
                Flags = NIF_INFO,
                Tip = string.Empty,
                Info = Truncate(message, 255),
                InfoTitle = Truncate(title, 63),
                InfoFlags = NIIF_INFO,
            };

            if (Shell_NotifyIconW(NIM_MODIFY, ref data))
                return true;

            Log.Error($"发送系统通知失败：{Marshal.GetLastWin32Error()}");
            return false;
        }
        catch (Exception ex)
        {
            Log.Error("发送系统通知失败", ex);
            return false;
        }
    }

    /// <summary>
    /// 取 Avalonia 托盘图标底层的窗口句柄与图标 ID。
    /// 这两项属于 Avalonia 内部实现，取不到时返回 false 走回退提示。
    /// </summary>
    private static bool TryGetTrayIdentity(TrayIcon trayIcon, out IntPtr window, out uint id)
    {
        window = IntPtr.Zero;
        id = 0;

        var impl = typeof(TrayIcon)
            .GetProperty("Impl", BindingFlags.Instance | BindingFlags.NonPublic)?
            .GetValue(trayIcon);
        if (impl is null)
            return false;

        var idField = impl.GetType()
            .GetField("_uniqueId", BindingFlags.Instance | BindingFlags.NonPublic);
        if (idField?.GetValue(impl) is not int uniqueId || uniqueId <= 0)
            return false;

        var platformType = impl.GetType().Assembly.GetType("Avalonia.Win32.Win32Platform");
        var platform = platformType?
            .GetProperty("Instance", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?
            .GetValue(null);
        var handle = platform?
            .GetType()
            .GetProperty("Handle", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?
            .GetValue(platform);

        if (handle is not IntPtr hwnd || hwnd == IntPtr.Zero)
            return false;

        window = hwnd;
        id = (uint)uniqueId;
        return true;
    }

    private static string Truncate(string text, int maxLength) =>
        string.IsNullOrEmpty(text) || text.Length <= maxLength ? text : text[..maxLength];
}
