using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using FluentUSB.Models;
using Microsoft.Win32;

namespace FluentUSB.Services;

/// <summary>
/// 翻页笔识别：翻页笔本质是 HID 键盘/多媒体复合设备，名字常常和普通键盘一样，
/// 所以主要依据“设备上报的按键能力表”判断（不需要读按键内容，也不需要管理员权限）。
/// </summary>
internal static class PresenterDeviceProbe
{
    private const ushort GenericDesktopPage = 0x01;
    private const ushort KeyboardUsage = 0x06;
    private const ushort KeyboardPage = 0x07;
    private const ushort ConsumerPage = 0x0C;

    private const int HidpStatusSuccess = 0x00110000;
    private const int HidpInput = 0;

    // 翻页笔常见按键：PageUp / PageDown / Esc / F5 / B / 句点
    private static readonly ushort[] PresenterKeyUsages = [0x4B, 0x4E, 0x29, 0x3E, 0x05, 0x37];

    private static readonly string[] NameKeywords =
    [
        "presenter", "laser", "pointer", "clicker", "remote", "pager",
        "翻页", "演示", "简报", "遥控",
    ];

    /// <summary>把 HID 接口路径归并到同一个物理设备（优先使用 ContainerID）。</summary>
    public static string ResolveGroupKey(string interfacePath)
    {
        var trimmed = interfacePath.Trim();
        if (trimmed.StartsWith(@"\\?\", StringComparison.Ordinal))
            trimmed = trimmed[4..];

        var parts = trimmed.Split('#');
        if (parts.Length >= 3 && parts[0].Equals("HID", StringComparison.OrdinalIgnoreCase))
        {
            var deviceId = parts[1];
            var instance = parts[2];
            var container = ReadContainerId($@"SYSTEM\CurrentControlSet\Enum\HID\{deviceId}\{instance}");
            if (!string.IsNullOrWhiteSpace(container))
                return container;

            // 读不到 ContainerID 时退回到 HID 设备 ID（仍能合并部分复合接口）
            return deviceId;
        }

        return trimmed;
    }

    /// <summary>检查一组 HID 接口是否构成键盘类设备；不是则返回 null。</summary>
    public static PresenterDeviceInfo? Probe(IReadOnlyList<string> interfacePaths, string groupKey,
        bool logDiagnostics = true)
    {
        if (interfacePaths.Count == 0)
            return null;

        var vid = 0;
        var pid = 0;
        var product = string.Empty;
        var manufacturer = string.Empty;
        var hasKeyboardCollection = false;
        var hasFullKeyboardRange = false;
        var keyboardUsages = new SortedSet<ushort>();
        var consumerUsages = new SortedSet<ushort>();

        foreach (var path in interfacePaths)
        {
            if (vid == 0)
                ParseVidPid(path, out vid, out pid);

            if (!TryReadCollection(path, out var snapshot))
                continue;

            if (string.IsNullOrWhiteSpace(product) && !string.IsNullOrWhiteSpace(snapshot.Product))
                product = snapshot.Product.Trim();
            if (string.IsNullOrWhiteSpace(manufacturer) && !string.IsNullOrWhiteSpace(snapshot.Manufacturer))
                manufacturer = snapshot.Manufacturer.Trim();

            if (snapshot.IsKeyboardCollection)
                hasKeyboardCollection = true;

            foreach (var (page, min, max, isRange) in snapshot.ButtonCaps)
            {
                if (page == KeyboardPage)
                {
                    if (AddUsageRange(keyboardUsages, min, max, isRange))
                        hasFullKeyboardRange = true;
                }
                else if (page == ConsumerPage)
                {
                    AddUsageRange(consumerUsages, min, max, isRange);
                }
            }
        }

        if (!hasKeyboardCollection)
            return null;

        var normalizedName = $"{product} {manufacturer}".ToLowerInvariant();
        var nameKeyword = NameKeywords.Any(normalizedName.Contains);
        var hasAlphaNumeric = keyboardUsages.Any(u => u is >= 0x04 and <= 0x27);
        var presenterKeyCount = keyboardUsages.Count(u => PresenterKeyUsages.Contains(u));

        // 教室/教学设备上不会频繁更换普通键盘，因此新插入的键盘类 HID 设备统一按翻页笔处理；
        // 如果误报，用户可在弹窗上点「这是普通键盘」把该型号记入忽略名单。
        var isPresenter = hasKeyboardCollection;

        var keyboardSummary = hasFullKeyboardRange
            ? "标准键盘按键范围"
            : FormatUsages(keyboardUsages);
        var consumerSummary = FormatUsages(consumerUsages);

        if (logDiagnostics)
        {
            Log.Info(
                $"HID 诊断：{product} | 厂商={manufacturer} | VID_{vid:X4}&PID_{pid:X4} | " +
                $"键盘集合={hasKeyboardCollection} 全键盘范围={hasFullKeyboardRange} 字母数字={hasAlphaNumeric} " +
                $"翻页键数={presenterKeyCount} 键盘按键=[{keyboardSummary}] 多媒体=[{consumerSummary}] " +
                $"名称关键词={nameKeyword} => 翻页笔={isPresenter}");
        }

        if (!isPresenter)
            return null;

        var displayName = string.IsNullOrWhiteSpace(product)
            ? $"USB 键盘设备 (VID_{vid:X4} PID_{pid:X4})"
            : product;

        var fingerprint = $"VID_{vid:X4}&PID_{pid:X4}|{product.ToLowerInvariant()}|{manufacturer.ToLowerInvariant()}";

        var usagesSummary = keyboardSummary;
        if (consumerUsages.Count > 0)
            usagesSummary = string.IsNullOrEmpty(usagesSummary)
                ? $"多媒体键 {consumerUsages.Count} 个"
                : $"{usagesSummary}；多媒体键 {consumerUsages.Count} 个";

        return new PresenterDeviceInfo
        {
            Fingerprint = fingerprint,
            DisplayName = displayName,
            Manufacturer = manufacturer,
            VendorId = vid,
            ProductId = pid,
            ContainerId = groupKey,
            UsagesSummary = usagesSummary,
            InterfacePath = interfacePaths[0],
        };
    }

    private static bool TryReadCollection(string interfacePath, out HidCollectionSnapshot snapshot)
    {
        snapshot = default;

        var handle = CreateFileW(interfacePath, 0, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle == new IntPtr(-1))
            return false;

        try
        {
            var product = ReadString(handle, isProduct: true);
            var manufacturer = ReadString(handle, isProduct: false);

            if (!HidD_GetPreparsedData(handle, out var preparsed))
                return false;

            try
            {
                var caps = new HidpCaps { Reserved = new ushort[17] };
                if (HidP_GetCaps(preparsed, ref caps) != HidpStatusSuccess)
                    return false;

                var buttonCaps = new List<UsageRange>();
                if (caps.NumberInputButtonCaps > 0)
                {
                    var count = caps.NumberInputButtonCaps;
                    var nativeCaps = new HidpButtonCaps[count];
                    for (var i = 0; i < nativeCaps.Length; i++)
                        nativeCaps[i].Reserved = new uint[10];

                    if (HidP_GetButtonCaps(HidpInput, nativeCaps, ref count, preparsed) == HidpStatusSuccess)
                    {
                        for (var i = 0; i < count; i++)
                        {
                            var item = nativeCaps[i];
                            var isRange = item.IsRange != 0;
                            buttonCaps.Add(new UsageRange(
                                item.UsagePage,
                                item.UsageMin,
                                isRange ? item.UsageMax : item.UsageMin,
                                isRange));
                        }
                    }
                }

                snapshot = new HidCollectionSnapshot(
                    product,
                    manufacturer,
                    caps.UsagePage == GenericDesktopPage && caps.Usage == KeyboardUsage,
                    buttonCaps);
                return true;
            }
            finally
            {
                HidD_FreePreparsedData(preparsed);
            }
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static string ReadString(IntPtr handle, bool isProduct)
    {
        try
        {
            var buffer = new StringBuilder(128);
            var ok = isProduct
                ? HidD_GetProductString(handle, buffer, buffer.Capacity * 2)
                : HidD_GetManufacturerString(handle, buffer, buffer.Capacity * 2);
            return ok ? buffer.ToString().Trim() : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>把按键用法范围写入集合；范围过大时返回 true，表示这是完整键盘范围。</summary>
    private static bool AddUsageRange(SortedSet<ushort> usages, ushort min, ushort max, bool isRange)
    {
        if (!isRange || max <= min)
        {
            usages.Add(min);
            return false;
        }

        var width = max - min + 1;
        if (width > 32)
            return true;

        for (var usage = (int)min; usage <= max; usage++)
            usages.Add((ushort)usage);
        return false;
    }

    private static string FormatUsages(IEnumerable<ushort> usages)
    {
        var parts = usages.Select(UsageName).ToList();
        return parts.Count == 0 ? string.Empty : string.Join("、", parts);
    }

    private static string UsageName(ushort usage) => usage switch
    {
        0x05 => "B",
        0x28 => "Enter",
        0x29 => "Esc",
        0x2B => "Tab",
        0x2C => "Space",
        0x37 => "句点",
        0x3D => "F4",
        0x3E => "F5",
        0x4A => "Home",
        0x4B => "PageUp",
        0x4C => "Delete",
        0x4D => "End",
        0x4E => "PageDown",
        0x4F => "右方向",
        0x50 => "左方向",
        0x51 => "下方向",
        0x52 => "上方向",
        _ => $"0x{usage:X2}",
    };

    private static void ParseVidPid(string path, out int vid, out int pid)
    {
        vid = ParseHexAfter(path, "VID_");
        pid = ParseHexAfter(path, "PID_");
    }

    private static int ParseHexAfter(string text, string marker)
    {
        var index = text.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (index < 0 || index + marker.Length + 4 > text.Length)
            return 0;

        return int.TryParse(text.AsSpan(index + marker.Length, 4), NumberStyles.HexNumber,
            CultureInfo.InvariantCulture, out var value)
            ? value
            : 0;
    }

    private static string? ReadContainerId(string subKeyPath)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(subKeyPath);
            return key?.GetValue("ContainerID") as string;
        }
        catch
        {
            return null;
        }
    }

    private readonly record struct UsageRange(ushort Page, ushort Min, ushort Max, bool IsRange);

    private readonly record struct HidCollectionSnapshot(
        string Product,
        string Manufacturer,
        bool IsKeyboardCollection,
        IReadOnlyList<UsageRange> ButtonCaps);

    private const uint FileShareReadWrite = 0x3;
    private const uint OpenExisting = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct HidpCaps
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
        public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HidpButtonCaps
    {
        public ushort UsagePage;
        public byte ReportId;
        public byte IsAlias;
        public ushort BitField;
        public ushort LinkCollection;
        public ushort LinkUsage;
        public ushort LinkUsagePage;
        public byte IsRange;
        public byte IsStringRange;
        public byte IsDesignatorRange;
        public byte IsAbsolute;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 10)]
        public uint[] Reserved;
        public ushort UsageMin;
        public ushort UsageMax;
        public ushort StringMin;
        public ushort StringMax;
        public ushort DesignatorMin;
        public ushort DesignatorMax;
        public ushort DataIndexMin;
        public ushort DataIndexMax;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("hid.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool HidD_GetProductString(IntPtr device, StringBuilder buffer, int bufferLength);

    [DllImport("hid.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool HidD_GetManufacturerString(IntPtr device, StringBuilder buffer, int bufferLength);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetPreparsedData(IntPtr device, out IntPtr preparsedData);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_FreePreparsedData(IntPtr preparsedData);

    [DllImport("hid.dll")]
    private static extern int HidP_GetCaps(IntPtr preparsedData, ref HidpCaps capabilities);

    [DllImport("hid.dll")]
    private static extern int HidP_GetButtonCaps(int reportType, [In, Out] HidpButtonCaps[] buttonCaps,
        ref ushort buttonCapsLength, IntPtr preparsedData);
}
