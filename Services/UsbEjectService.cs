using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace FluentUSB.Services;

/// <summary>
/// 安全弹出 U 盘：锁定卷 → 卸载卷 → 优先移除整个设备节点（与系统「安全删除硬件」一致），
/// 失败时退回为弹出介质。移除设备节点能让 Windows 的安全移除托盘图标同步消失。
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
    private const uint IoctlStorageGetDeviceNumber = 0x002D1080;

    private const uint DigcfPresent = 0x02;
    private const uint DigcfDeviceInterface = 0x10;
    private const int CrSuccess = 0;

    private static readonly IntPtr InvalidHandle = new(-1);
    private static readonly Guid DiskInterfaceClass = new("53f56307-b6bf-11d0-94f2-00a0c91efb8b");

    public readonly record struct EjectResult(bool Success, string Message);

    public static EjectResult TryEject(string driveLetter)
    {
        var letter = NormalizeLetter(driveLetter);
        if (letter is null)
            return new EjectResult(false, "无效的盘符。");

        var path = $@"\\.\{letter}:";
        var handle = OpenVolume(path);
        if (handle == InvalidHandle)
            return new EjectResult(false, "无法访问该 U 盘，可能已被拔出。");

        var hasDeviceNumber = false;
        uint deviceNumber = 0;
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

            hasDeviceNumber = TryGetDeviceNumber(handle, out deviceNumber);
        }
        finally
        {
            // 先释放卷锁，否则设备可能因仍被占用而拒绝移除
            CloseHandle(handle);
        }

        // 优先移除整个设备节点：托盘里的「安全删除硬件」图标也会随之消失
        if (hasDeviceNumber && TryRemoveDeviceNode(deviceNumber))
            return new EjectResult(true, "已安全弹出。");

        // 退路：只弹出介质。部分设备不会移除设备节点，托盘图标可能短暂残留
        return EjectMedia(path, hasDeviceNumber, deviceNumber);
    }

    private static IntPtr OpenVolume(string path) =>
        CreateFile(path, GenericRead | GenericWrite, FileShareRead | FileShareWrite,
            IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);

    private static EjectResult EjectMedia(string path, bool hasDeviceNumber, uint deviceNumber)
    {
        // 卷已卸载后 \\.\X: 可能无法重新打开，优先用物理驱动器句柄
        if (hasDeviceNumber)
        {
            var physical = $@"\\.\PhysicalDrive{deviceNumber}";
            var physicalHandle = CreateFile(physical, GenericRead | GenericWrite,
                FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            if (physicalHandle != InvalidHandle)
            {
                try
                {
                    if (DeviceIoControl(physicalHandle, IoctlStorageEjectMedia, IntPtr.Zero, 0,
                            IntPtr.Zero, 0, out _, IntPtr.Zero))
                        return new EjectResult(true, "已安全弹出。");
                }
                finally
                {
                    CloseHandle(physicalHandle);
                }
            }
        }

        var handle = OpenVolume(path);
        if (handle == InvalidHandle)
            return new EjectResult(false, "无法访问该 U 盘，可能已被拔出。");

        try
        {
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
    /// 找到盘符对应的磁盘设备节点，并请求 PnP 管理器移除整个设备。
    /// 这正是系统「安全删除硬件」走的路径，因此托盘图标会同步清理。
    /// </summary>
    private static bool TryRemoveDeviceNode(uint deviceNumber)
    {
        var instanceId = FindDiskInstanceId(deviceNumber);
        if (instanceId is null)
        {
            Log.Info($"未找到磁盘设备节点（设备号 {deviceNumber}），改用弹出介质");
            return false;
        }

        if (CM_Locate_DevNodeW(out var devInst, instanceId, 0) != CrSuccess)
        {
            Log.Info($"定位设备节点失败：{instanceId}");
            return false;
        }

        // 磁盘节点（如 USBSTOR\DISK）的父节点才是可整体移除的 USB 设备；
        // 用设备实例 ID 判断，避免误弹到 PCI/SCSI 等不可移除的总线节点。
        var target = devInst;
        if (CM_Get_Parent(out var parent, devInst, 0) == CrSuccess
            && TryGetDeviceId(parent, out var parentId)
            && parentId.StartsWith("USB\\", StringComparison.OrdinalIgnoreCase))
        {
            target = parent;
        }

        var result = CM_Request_Device_EjectW(target, out _, IntPtr.Zero, 0, 0);
        if (result != CrSuccess)
            Log.Info($"移除设备节点失败（CM 返回 {result}），改用弹出介质");

        return result == CrSuccess;
    }

    /// <summary>枚举磁盘设备接口，按存储设备号找到对应的设备实例 ID。</summary>
    private static string? FindDiskInstanceId(uint deviceNumber)
    {
        var interfaceClass = DiskInterfaceClass;
        var deviceInfoSet = SetupDiGetClassDevsW(ref interfaceClass, null, IntPtr.Zero,
            DigcfPresent | DigcfDeviceInterface);
        if (deviceInfoSet == InvalidHandle)
            return null;

        try
        {
            var interfaceData = new SpDeviceInterfaceData
            {
                cbSize = (uint)Marshal.SizeOf<SpDeviceInterfaceData>(),
            };

            for (uint index = 0;
                 SetupDiEnumDeviceInterfaces(deviceInfoSet, IntPtr.Zero, ref interfaceClass, index,
                     ref interfaceData);
                 index++)
            {
                // 第一次调用只用于获取所需缓冲区大小，返回值必然是 false
                SetupDiGetDeviceInterfaceDetailW(deviceInfoSet, ref interfaceData, IntPtr.Zero, 0,
                    out var requiredSize, IntPtr.Zero);
                if (requiredSize <= 0)
                    continue;

                var detail = Marshal.AllocHGlobal(requiredSize);
                try
                {
                    // SP_DEVICE_INTERFACE_DETAIL_DATA_W.cbSize 在 x64 为 8、x86 为 6
                    Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);

                    var infoData = new SpDevInfoData
                    {
                        cbSize = (uint)Marshal.SizeOf<SpDevInfoData>(),
                    };

                    if (!SetupDiGetDeviceInterfaceDetailW(deviceInfoSet, ref interfaceData, detail,
                            requiredSize, out _, ref infoData))
                        continue;

                    var diskPath = Marshal.PtrToStringUni(detail + 4);
                    if (string.IsNullOrEmpty(diskPath) || !MatchesDeviceNumber(diskPath, deviceNumber))
                        continue;

                    var builder = new StringBuilder(512);
                    return SetupDiGetDeviceInstanceIdW(deviceInfoSet, ref infoData, builder,
                        builder.Capacity, out _)
                        ? builder.ToString()
                        : null;
                }
                finally
                {
                    Marshal.FreeHGlobal(detail);
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(deviceInfoSet);
        }

        return null;
    }

    /// <summary>读取设备实例 ID，如 "USB\VID_...&amp;PID_...\..."。</summary>
    private static bool TryGetDeviceId(uint devInst, out string deviceId)
    {
        var buffer = new StringBuilder(512);
        if (CM_Get_Device_IDW(devInst, buffer, buffer.Capacity, 0) != CrSuccess)
        {
            deviceId = string.Empty;
            return false;
        }

        deviceId = buffer.ToString();
        return true;
    }

    private static bool MatchesDeviceNumber(string diskPath, uint deviceNumber)
    {
        var handle = CreateFile(diskPath, 0, FileShareRead | FileShareWrite,
            IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle == InvalidHandle)
            return false;

        try
        {
            return TryGetDeviceNumber(handle, out var number) && number == deviceNumber;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static bool TryGetDeviceNumber(IntPtr handle, out uint deviceNumber)
    {
        deviceNumber = 0;

        var size = Marshal.SizeOf<StorageDeviceNumber>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!DeviceIoControl(handle, IoctlStorageGetDeviceNumber, IntPtr.Zero, 0,
                    buffer, size, out _, IntPtr.Zero))
                return false;

            deviceNumber = Marshal.PtrToStructure<StorageDeviceNumber>(buffer).DeviceNumber;
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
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

        if (text.Length > 2 && text[2] != '\\')
            return null;

        return char.ToUpperInvariant(text[0]).ToString();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StorageDeviceNumber
    {
        public uint DeviceType;
        public uint DeviceNumber;
        public uint PartitionNumber;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDeviceInterfaceData
    {
        public uint cbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDevInfoData
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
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

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(
        ref Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(
        IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid,
        uint memberIndex, ref SpDeviceInterfaceData deviceInterfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(
        IntPtr deviceInfoSet, ref SpDeviceInterfaceData deviceInterfaceData,
        IntPtr deviceInterfaceDetailData, int deviceInterfaceDetailDataSize,
        out int requiredSize, IntPtr deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(
        IntPtr deviceInfoSet, ref SpDeviceInterfaceData deviceInterfaceData,
        IntPtr deviceInterfaceDetailData, int deviceInterfaceDetailDataSize,
        out int requiredSize, ref SpDevInfoData deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInstanceIdW(
        IntPtr deviceInfoSet, ref SpDevInfoData deviceInfoData,
        StringBuilder deviceInstanceId, int deviceInstanceIdSize, out int requiredSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Locate_DevNodeW(out uint devInst, string deviceId, uint flags);

    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Get_Parent(out uint parent, uint devInst, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_IDW(
        uint devInst, StringBuilder buffer, int bufferLength, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Request_Device_EjectW(
        uint devInst, out int vetoType, IntPtr vetoName, int nameLength, uint flags);
}
