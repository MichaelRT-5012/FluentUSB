using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using FluentUSB.Models;

namespace FluentUSB.Services;

/// <summary>
/// 监听新插入的 HID 接口，按物理设备合并去抖后交给 <see cref="PresenterDeviceProbe"/> 识别。
/// 识别到翻页笔且不在忽略/纠正名单时，在 UI 线程抛出 <see cref="PresenterArrived"/>。
/// </summary>
public sealed class PresenterDetectionService : IDisposable
{
    private const int DebounceMilliseconds = 700;
    private const int DuplicateWindowSeconds = 5;

    private readonly Dictionary<string, PendingGroup> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _recentlyNotified = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private bool _disposed;

    /// <summary>识别到翻页笔（UI 线程回调）。</summary>
    public event Action<PresenterDeviceInfo>? PresenterArrived;

    /// <summary>收到 HID 设备接口到达通知（可在任意线程调用）。</summary>
    public void HandleHidArrival(string interfacePath)
    {
        if (!SettingsStore.Current.PresenterToastEnabled)
            return;

        if (string.IsNullOrWhiteSpace(interfacePath))
            return;

        // 只关心 USB HID 接口路径（形如 \\?\HID#VID_xxxx&PID_xxxx...）
        if (!interfacePath.Contains("VID_", StringComparison.OrdinalIgnoreCase)
            || !interfacePath.Contains("PID_", StringComparison.OrdinalIgnoreCase))
            return;

        string key;
        try
        {
            key = PresenterDeviceProbe.ResolveGroupKey(interfacePath);
        }
        catch (Exception ex)
        {
            Log.Warn($"解析 HID 设备标识失败，将按接口路径单独处理：{ex.Message}");
            key = interfacePath;
        }

        lock (_gate)
        {
            if (_disposed)
                return;

            if (!_pending.TryGetValue(key, out var group))
            {
                group = new PendingGroup();
                _pending[key] = group;
            }

            if (!group.Paths.Contains(interfacePath, StringComparer.OrdinalIgnoreCase))
                group.Paths.Add(interfacePath);

            // 复合设备的多个接口会连续到达，等所有接口到齐后再统一探测
            group.Cts?.Cancel();
            group.Cts = new CancellationTokenSource();
            _ = DebounceAsync(key, group, group.Cts.Token);
        }
    }

    private async Task DebounceAsync(string key, PendingGroup group, CancellationToken token)
    {
        try
        {
            await Task.Delay(DebounceMilliseconds, token);

            List<string> paths;
            lock (_gate)
            {
                if (_disposed || !_pending.TryGetValue(key, out var current) || !ReferenceEquals(current, group))
                    return;

                paths = [.. group.Paths];
                _pending.Remove(key);
            }

            var info = await Task.Run(() => PresenterDeviceProbe.Probe(paths, key), token);
            if (info is null)
                return;

            var settings = SettingsStore.Current;
            if (!settings.PresenterToastEnabled)
                return;

            if (settings.PresenterBaseline.Contains(key, StringComparer.OrdinalIgnoreCase))
            {
                Log.Info($"设备已在基线中，不提示：{info.DisplayName}（{key}）");
                return;
            }

            if (IsIgnored(info.Fingerprint))
            {
                Log.Info($"设备已标记为普通键盘，不提示：{info.DisplayName}（{info.Fingerprint}）");
                return;
            }

            var now = DateTime.UtcNow;
            lock (_gate)
            {
                if (_disposed)
                    return;

                if (_recentlyNotified.TryGetValue(key, out var last)
                    && (now - last).TotalSeconds < DuplicateWindowSeconds)
                    return;

                _recentlyNotified[key] = now;
            }

            Log.Info($"识别到新增键盘类设备（翻页笔）：{info.DisplayName}（{info.Fingerprint}），准备提示");
            Dispatcher.UIThread.Post(() => PresenterArrived?.Invoke(info));
        }
        catch (OperationCanceledException)
        {
            // 同一设备的新接口到达或服务退出时会取消上一轮等待
        }
        catch (Exception ex)
        {
            Log.Error("翻页笔识别失败", ex);
        }
    }

    private static bool IsIgnored(string fingerprint)
    {
        var list = SettingsStore.Current.PresenterIgnoreList;
        return list.Any(item => string.Equals(item, fingerprint, StringComparison.OrdinalIgnoreCase));
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            foreach (var group in _pending.Values)
                group.Cts?.Cancel();
            _pending.Clear();
            _recentlyNotified.Clear();
        }
    }

    private sealed class PendingGroup
    {
        public List<string> Paths { get; } = [];
        public CancellationTokenSource? Cts { get; set; }
    }
}
