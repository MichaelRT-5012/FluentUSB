using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace FluentUSB.Services;

/// <summary>
/// 安全弹出 U 盘：锁定卷 → 卸载卷 → 允许移除 → 弹出介质。
/// 不申请管理员权限；U 盘被占用时锁卷会失败，由界面提示用户关闭占用程序。
/// </summary>
internal static class UsbEjectService
{
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;

    // CTL_CODE(FILE_DEVICE_FILE_SYSTEM=0x09, ...) 与存储类 IOCTL
    private const uint FsctlLockVolume = 0x00090018;
    private const uint FsctlDismountVolume = 0x00090020;
    private const uint IoctlStorageMediaRemoval = 0x002D4804;
    private const uint IoctlStorageEjectMedia = 0x002D4808;

    private static readonly IntPtr InvalidHandle = new(-1);

    public readonly record struct EjectResult(bool Success, string Message);

    public static EjectResult TryEject(string driveLetter)
    {
        var letter = NormalizeLetter(driveLetter);
        if (letter is null)
            return new EjectResult(false, "无效的盘符。");

        var path = $@"\\.\{letter}:";
        var handle = CreateFile(path, GenericRead | GenericWrite,
            FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);

        if (handle == InvalidHandle)
            return new EjectResult(false, "无法访问该 U 盘，可能已被拔出。");

        try
        {
            // 资源管理器/索引服务可能短暂持有卷，重试几次再判定为占用
            var locked = false;
            for (var attempt = 0; attempt < 5; attempt++)
            {
                if (DeviceIoControl(handle, FsctlLockVolume, IntPtr.Zero, 0,
                        IntPtr.Zero, 0, out _, IntPtr.Zero))
                {
                    locked = true;
                    break;
                }

                Thread.Sleep(150);
            }

            if (!locked)
                return new EjectResult(false, "U 盘正在被占用，请关闭正在使用它的程序或文件后重试。");

            DeviceIoControl(handle, FsctlDismountVolume, IntPtr.Zero, 0,
                IntPtr.Zero, 0, out _, IntPtr.Zero);

            // 解除「禁止移除」，否则部分读卡器/硬盘盒会拒绝弹出
            var allowRemoval = new byte[1];
            DeviceIoControl(handle, IoctlStorageMediaRemoval, allowRemoval, allowRemoval.Length,
                IntPtr.Zero, 0, out _, IntPtr.Zero);

            if (!DeviceIoControl(handle, IoctlStorageEjectMedia, IntPtr.Zero, 0,
                    IntPtr.Zero, 0, out _, IntPtr.Zero))
                return new EjectResult(false, "弹出失败，请稍后重试。");

            return new EjectResult(true, "已安全弹出。");
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    /// <summary>
    /// 只接受 "D"、"D:"、"D:\" 这类真实盘符写法；
    /// 示例盘的 "DEMO:" 等虚拟路径会被拒绝，避免误弹到真实 D 盘。
    /// </summary>
    private static string? NormalizeLetter(string driveLetter)
    {
        var text = driveLetter.Trim();
        if (text.Length is < 1 or > 3 || !char.IsAsciiLetter(text[0]))
            return null;

        if (text.Length > 1 && text[1] != ':')
            return null;

        return char.ToUpperInvariant(text[0]).ToString();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFile(
        string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    private static extern bool DeviceIoControl(
        IntPtr device, uint controlCode, IntPtr inBuffer, int inBufferSize,
        IntPtr outBuffer, int outBufferSize, out int bytesReturned, IntPtr overlapped);

    [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    private static extern bool DeviceIoControl(
        IntPtr device, uint controlCode, byte[] inBuffer, int inBufferSize,
        IntPtr outBuffer, int outBufferSize, out int bytesReturned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
