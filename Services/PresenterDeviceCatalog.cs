using System;
using System.Collections.Generic;
using System.Linq;
using FluentUSB.Models;
using Microsoft.Win32;

namespace FluentUSB.Services;

/// <summary>当前连接的一个键盘类 HID 设备及其在基线/忽略名单中的状态。</summary>
public sealed record PresenterDeviceRecord(PresenterDeviceInfo Info, bool IsInBaseline, bool IsIgnored);

/// <summary>枚举当前已连接的键盘类 HID 设备，以及录入/比较基线。</summary>
public static class PresenterDeviceCatalog
{
    private const string HidDeviceInterfaceClassKey =
        @"SYSTEM\CurrentControlSet\Control\DeviceClasses\{4d1e55b2-f16f-11cf-88cb-001111000030}";

    /// <summary>枚举当前所有带键盘集合的 HID 设备（按物理设备合并）。</summary>
    public static IReadOnlyList<PresenterDeviceRecord> EnumerateCurrentKeyboards()
    {
        var groups = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(HidDeviceInterfaceClassKey);
            if (root is null)
                return [];

            foreach (var name in root.GetSubKeyNames())
            {
                var path = ToInterfacePath(name);
                if (path is null
                    || !path.Contains("VID_", StringComparison.OrdinalIgnoreCase)
                    || !path.Contains("PID_", StringComparison.OrdinalIgnoreCase))
                    continue;

                string key;
                try
                {
                    key = PresenterDeviceProbe.ResolveGroupKey(path);
                }
                catch
                {
                    key = path;
                }

                if (!groups.TryGetValue(key, out var paths))
                {
                    paths = [];
                    groups[key] = paths;
                }

                if (!paths.Contains(path, StringComparer.OrdinalIgnoreCase))
                    paths.Add(path);
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"枚举键盘类 HID 设备失败：{ex.Message}");
            return [];
        }

        var settings = SettingsStore.Current;
        var baseline = new HashSet<string>(settings.PresenterBaseline, StringComparer.OrdinalIgnoreCase);
        var ignored = new HashSet<string>(settings.PresenterIgnoreList, StringComparer.OrdinalIgnoreCase);
        var results = new List<PresenterDeviceRecord>();

        foreach (var (key, paths) in groups)
        {
            var info = PresenterDeviceProbe.Probe(paths, key, logDiagnostics: false);
            if (info is null)
                continue;

            results.Add(new PresenterDeviceRecord(
                info,
                baseline.Contains(key),
                ignored.Contains(info.Fingerprint)));
        }

        return results
            .OrderBy(r => r.Info.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(r => r.Info.VendorId)
            .ThenBy(r => r.Info.ProductId)
            .ToList();
    }

    /// <summary>把当前所有键盘类设备记为基线并保存。</summary>
    public static int RecordBaseline()
    {
        var records = EnumerateCurrentKeyboards();
        var keys = records
            .Select(r => r.Info.ContainerId)
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        SettingsStore.Current.PresenterBaseline = keys;
        SettingsStore.NotifyGeneral();
        Log.Info($"已录入键盘设备基线：{keys.Count} 个设备");

        foreach (var record in records)
            Log.Info($"基线设备：{record.Info.DisplayName}（{record.Info.Fingerprint} / {record.Info.ContainerId}）");

        return keys.Count;
    }

    private static string? ToInterfacePath(string subKeyName)
    {
        if (subKeyName.StartsWith("##?#", StringComparison.Ordinal))
            return @"\\?\" + subKeyName[4..];

        if (subKeyName.StartsWith(@"\\?\", StringComparison.Ordinal))
            return subKeyName;

        return null;
    }
}
