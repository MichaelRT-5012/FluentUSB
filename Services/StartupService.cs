using System;
using System.Runtime.InteropServices;

namespace FluentUSB.Services;

/// <summary>
/// 通过注册表 HKCU\Software\Microsoft\Windows\CurrentVersion\Run 管理开机自启。
/// 只写当前用户，无需管理员权限。
/// </summary>
internal static class StartupService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "FluentUSB";

    private static readonly IntPtr HkeyCurrentUser = unchecked((IntPtr)0x80000001);

    private const int KeyQueryValue = 0x0001;
    private const int KeySetValue = 0x0002;
    private const int RegSz = 1;
    private const int ErrorSuccess = 0;
    private const int ErrorFileNotFound = 2;

    /// <summary>注册表中是否已有本程序的自启项。</summary>
    public static bool IsEnabled
    {
        get
        {
            if (RegOpenKeyEx(HkeyCurrentUser, RunKeyPath, 0, KeyQueryValue, out var key) != ErrorSuccess)
                return false;

            try
            {
                // 先查值所需长度，存在即视为已启用
                var size = 0;
                var result = RegQueryValueEx(key, ValueName, IntPtr.Zero, out _, IntPtr.Zero, ref size);
                return result == ErrorSuccess && size > 0;
            }
            finally
            {
                RegCloseKey(key);
            }
        }
    }

    /// <summary>写入或移除自启项；注册表不可写时返回 false，调用方回退界面状态。</summary>
    public static bool SetEnabled(bool enabled)
    {
        if (enabled && string.IsNullOrEmpty(Environment.ProcessPath))
            return false;

        if (RegOpenKeyEx(HkeyCurrentUser, RunKeyPath, 0, KeySetValue, out var key) != ErrorSuccess)
            return false;

        try
        {
            if (enabled)
            {
                var command = $"\"{Environment.ProcessPath}\"";
                var bytes = (uint)((command.Length + 1) * sizeof(char));
                return RegSetValueEx(key, ValueName, 0, RegSz, command, bytes) == ErrorSuccess;
            }

            var removeResult = RegDeleteValue(key, ValueName);
            // 值本来就不存在时也算成功
            return removeResult == ErrorSuccess || removeResult == ErrorFileNotFound;
        }
        catch (Exception ex)
        {
            Log.Error("写入开机自启项失败", ex);
            return false;
        }
        finally
        {
            RegCloseKey(key);
        }
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegOpenKeyExW", SetLastError = true)]
    private static extern int RegOpenKeyEx(IntPtr hKey, string lpSubKey, int ulOptions, int samDesired,
        out IntPtr phkResult);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegSetValueExW", SetLastError = true)]
    private static extern int RegSetValueEx(IntPtr hKey, string lpValueName, int reserved, int dwType,
        string lpData, uint cbData);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegDeleteValueW", SetLastError = true)]
    private static extern int RegDeleteValue(IntPtr hKey, string lpValueName);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegQueryValueExW", SetLastError = true)]
    private static extern int RegQueryValueEx(IntPtr hKey, string lpValueName, IntPtr lpReserved, out int lpType,
        IntPtr lpData, ref int lpcbData);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern int RegCloseKey(IntPtr hKey);
}
