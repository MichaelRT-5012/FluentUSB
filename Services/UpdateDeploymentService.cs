using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentUSB.Models;

namespace FluentUSB.Services;

/// <summary>下载进度（字节）。</summary>
internal readonly record struct UpdateDownloadProgress(long Received, long Total)
{
    public double Percent => Total <= 0 ? 0 : Math.Clamp(Received * 100.0 / Total, 0, 100);
}

/// <summary>
/// 自动更新的下载与部署：单文件自包含 exe 的“自替换”。
/// 程序目录可写时直接重命名自身并放入新 exe；不可写（如 Program Files）时通过 UAC 提权执行同样的替换。
/// 旧版本保留为 .old，下次启动时清理，便于失败回滚。
/// </summary>
internal static class UpdateDeploymentService
{
    /// <summary>更新包下载目录（位于用户目录，避免污染程序目录）。</summary>
    private static string UpdatesDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FluentUSB", "updates");

    /// <summary>启动时清理上次更新残留的旧程序与下载缓存。</summary>
    public static void CleanupAtStartup()
    {
        var exe = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(exe))
            TryDeleteFile(exe + ".old");

        TryDeleteDirectory(UpdatesDirectory);
    }

    /// <summary>下载并校验更新包，返回本地文件路径。优先自适应分段并行下载，失败回退单线程。</summary>
    public static async Task<string> DownloadAsync(
        ReleaseAsset asset, IProgress<UpdateDownloadProgress>? progress, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(asset.DownloadUrl))
            throw new InvalidOperationException("更新包缺少下载地址");

        Directory.CreateDirectory(UpdatesDirectory);
        var target = Path.Combine(UpdatesDirectory, asset.Name);
        var partial = target + ".part";

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        var segments = CalculateSegments(asset.Size);
        var parallel = false;

        try
        {
            if (segments > 1)
            {
                try
                {
                    await DownloadSegmentsAsync(http, asset.DownloadUrl, partial, asset.Size, segments, progress, token);
                    parallel = true;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // GitHub 偶发限流或中间节点不支持 Range 时回退单线程，保证能更新
                    Log.Warn($"多线程下载失败，回退单线程：{ex.Message}");
                    CleanupSegmentFiles(partial);
                    progress?.Report(new UpdateDownloadProgress(0, asset.Size));
                }
            }

            if (!parallel)
                await DownloadSingleAsync(http, asset.DownloadUrl, partial, asset.Size, progress, token);

            var size = new FileInfo(partial).Length;
            if (asset.Size > 0 && size != asset.Size)
                throw new IOException($"更新包大小不符（期望 {asset.Size} 字节，实际 {size} 字节）");

            // GitHub 会为较新的资产提供 sha256；没有时只做大小校验
            if (!string.IsNullOrEmpty(asset.Sha256))
            {
                var hash = await ComputeSha256Async(partial, token);
                if (!hash.Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("更新包校验失败（SHA-256 不匹配），已中止安装");
            }

            File.Move(partial, target, true);
            Log.Info($"更新包已下载：{target}（{size} 字节，{(parallel ? $"{segments} 段并行" : "单线程")}）");
            return target;
        }
        catch
        {
            TryDeleteFile(partial);
            CleanupSegmentFiles(partial);
            throw;
        }
    }

    /// <summary>按文件大小自适应分段：约 2MB 一段，限制在 8～32 段。</summary>
    private static int CalculateSegments(long total)
    {
        if (total < 1L << 20)
            return 1;

        const long segmentSize = 2L << 20;
        return (int)Math.Clamp(total / segmentSize, 8, 32);
    }

    private static async Task DownloadSingleAsync(
        HttpClient http, string url, string partial, long expectedSize,
        IProgress<UpdateDownloadProgress>? progress, CancellationToken token)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();

        var total = response.Content.Headers.ContentLength ?? expectedSize;
        long received = 0;

        await using var source = await response.Content.ReadAsStreamAsync(token);
        await using var destination = new FileStream(
            partial, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

        var buffer = new byte[81920];
        int read;
        while ((read = await source.ReadAsync(buffer, token)) > 0)
        {
            await destination.WriteAsync(buffer.AsMemory(0, read), token);
            received += read;
            progress?.Report(new UpdateDownloadProgress(received, total));
        }
    }

    private static async Task DownloadSegmentsAsync(
        HttpClient http, string url, string partial, long total, int segments,
        IProgress<UpdateDownloadProgress>? progress, CancellationToken token)
    {
        var partPaths = new string[segments];
        var segmentSize = (total + segments - 1) / segments;
        long received = 0;

        try
        {
            var tasks = new List<Task>(segments);
            for (var index = 0; index < segments; index++)
            {
                var start = index * segmentSize;
                if (start >= total)
                    break;

                var end = Math.Min(total - 1, start + segmentSize - 1);
                var path = $"{partial}.{index}";
                partPaths[index] = path;

                tasks.Add(DownloadSegmentAsync(http, url, path, start, end, bytes =>
                {
                    var current = Interlocked.Add(ref received, bytes);
                    progress?.Report(new UpdateDownloadProgress(current, total));
                }, token));
            }

            await Task.WhenAll(tasks);

            // 按顺序合并分段，最终文件顺序才是正确的
            await using var output = new FileStream(
                partial, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true);
            foreach (var path in partPaths)
            {
                if (path is null)
                    continue;

                await using var input = new FileStream(
                    path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
                await input.CopyToAsync(output, 1 << 20, token);
            }
        }
        finally
        {
            foreach (var path in partPaths)
            {
                if (path is not null)
                    TryDeleteFile(path);
            }
        }
    }

    private static async Task DownloadSegmentAsync(
        HttpClient http, string url, string path, long start, long end,
        Action<long> report, CancellationToken token)
    {
        const int maxAttempts = 3;
        long segmentWritten = 0;

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Range = new RangeHeaderValue(start, end);

                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                if (response.StatusCode != System.Net.HttpStatusCode.PartialContent)
                    throw new IOException($"服务器不支持分段下载（HTTP {(int)response.StatusCode}）");

                await using var source = await response.Content.ReadAsStreamAsync(token);
                await using var destination = new FileStream(
                    path, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

                var buffer = new byte[81920];
                segmentWritten = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, token)) > 0)
                {
                    await destination.WriteAsync(buffer.AsMemory(0, read), token);
                    segmentWritten += read;
                    report(read);
                }

                var expected = end - start + 1;
                if (segmentWritten != expected)
                    throw new IOException($"分段长度不符（期望 {expected} 字节，实际 {segmentWritten} 字节）");

                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && attempt < maxAttempts)
            {
                // 重试前把这段已计入的进度退回，避免总进度虚高
                if (segmentWritten > 0)
                {
                    report(-segmentWritten);
                    segmentWritten = 0;
                }

                Log.Warn($"分段下载重试（第 {attempt} 次）：{ex.Message}");
                await Task.Delay(400 * attempt, token);
            }
        }
    }

    /// <summary>删除分段临时文件（partial.0、partial.1 …）。</summary>
    private static void CleanupSegmentFiles(string partial)
    {
        try
        {
            var directory = Path.GetDirectoryName(partial);
            if (directory is null || !Directory.Exists(directory))
                return;

            foreach (var file in Directory.EnumerateFiles(directory, Path.GetFileName(partial) + ".*"))
                TryDeleteFile(file);
        }
        catch (Exception ex)
        {
            Log.Warn($"清理分段文件失败：{ex.Message}");
        }
    }

    /// <summary>用下载好的 exe 替换当前程序；成功后可调用 RestartApplication 生效。</summary>
    public static bool TryApply(string newExePath, out string error)
    {
        error = string.Empty;

        var currentExe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(currentExe) || !File.Exists(currentExe))
        {
            error = "无法定位当前程序文件";
            return false;
        }

        if (!File.Exists(newExePath))
        {
            error = "更新包不存在，请重新下载";
            return false;
        }

        var directory = Path.GetDirectoryName(currentExe);
        if (string.IsNullOrEmpty(directory))
        {
            error = "无法定位程序目录";
            return false;
        }

        var oldExe = currentExe + ".old";

        // UIA 置顶模式：更新包本身不带 uiAccess 清单和签名，直接覆盖 Program Files 副本会丢失 UIA 令牌，
        // 因此改走 UIA 准备脚本，对新 exe 重新写入清单并复用本机证书签名后再安装。
        var useUiaCopy = SettingsStore.Current.ToastWindowLevel == ToastWindowLevel.UIAccess
            && (UiaAccessService.IsCurrentInstalledCopy || UiaAccessService.InstalledCopyExists);

        if (useUiaCopy)
        {
            var runningInstalledCopy = UiaAccessService.IsCurrentInstalledCopy;

            // 从便携路径运行时先照常更新便携 exe（保持普通未签名版本，带 uiAccess 清单的 exe 不能在非安全目录启动）
            if (!runningInstalledCopy)
            {
                var portableApplied = IsDirectoryWritable(directory)
                    ? TryApplyDirect(newExePath, currentExe, oldExe, out error)
                    : TryApplyElevated(newExePath, currentExe, oldExe, out error);
                if (!portableApplied)
                    return false;
            }

            if (!UiaAccessService.InstallSignedCopy(newExePath, out var uiaError))
            {
                error = runningInstalledCopy
                    ? uiaError
                    : $"当前程序已更新，但 UIA 副本更新失败：{uiaError}";
                return false;
            }

            Log.Info($"更新已应用（含 UIA 副本重新签名）：{newExePath} → {UiaAccessService.InstalledExePath}");
            return true;
        }

        return IsDirectoryWritable(directory)
            ? TryApplyDirect(newExePath, currentExe, oldExe, out error)
            : TryApplyElevated(newExePath, currentExe, oldExe, out error);
    }

    private static bool TryApplyDirect(string newExePath, string currentExe, string oldExe, out string error)
    {
        error = string.Empty;
        TryDeleteFile(oldExe);

        try
        {
            // 运行中的 exe 允许在同卷内改名，因此可以先把旧版本挪开
            File.Move(currentExe, oldExe);
        }
        catch (Exception ex)
        {
            error = $"无法重命名当前程序：{ex.Message}";
            return false;
        }

        try
        {
            File.Copy(newExePath, currentExe, true);
            Log.Info($"更新已应用：{newExePath} → {currentExe}");
            return true;
        }
        catch (Exception ex)
        {
            // 回滚：把旧版本放回原位，避免程序目录变成不可启动的状态
            try
            {
                if (!File.Exists(currentExe) && File.Exists(oldExe))
                    File.Move(oldExe, currentExe);
            }
            catch (Exception rollbackEx)
            {
                Log.Error("回滚旧版本失败", rollbackEx);
            }

            error = $"替换程序文件失败：{ex.Message}";
            return false;
        }
    }

    /// <summary>程序目录不可写时，用 UAC 提权执行移动与复制。</summary>
    private static bool TryApplyElevated(string newExePath, string currentExe, string oldExe, out string error)
    {
        error = string.Empty;
        var scriptPath = Path.Combine(Path.GetTempPath(), $"FluentUSB-update-{Guid.NewGuid():N}.ps1");
        var script = string.Join(Environment.NewLine,
            "$ErrorActionPreference = 'Stop'",
            "try {",
            $"  if (Test-Path -LiteralPath {Quote(oldExe)}) {{ Remove-Item -LiteralPath {Quote(oldExe)} -Force }}",
            $"  Move-Item -LiteralPath {Quote(currentExe)} -Destination {Quote(oldExe)} -Force",
            $"  Copy-Item -LiteralPath {Quote(newExePath)} -Destination {Quote(currentExe)} -Force",
            "  exit 0",
            "} catch {",
            "  try {",
            $"    if ((Test-Path -LiteralPath {Quote(oldExe)}) -and -not (Test-Path -LiteralPath {Quote(currentExe)})) {{",
            $"      Move-Item -LiteralPath {Quote(oldExe)} -Destination {Quote(currentExe)} -Force",
            "    }",
            "  } catch { }",
            "  exit 1",
            "}");

        try
        {
            // Windows PowerShell 5.1 会把不带 BOM 的脚本按 ANSI 解码，中文路径会变成乱码
            File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        }
        catch (Exception ex)
        {
            error = $"无法创建更新脚本：{ex.Message}";
            return false;
        }

        try
        {
            var info = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\"",
            };

            using var process = Process.Start(info);
            if (process is null)
            {
                error = "无法启动更新进程";
                return false;
            }

            if (!process.WaitForExit(90_000))
            {
                error = "更新进程等待超时";
                return false;
            }

            if (process.ExitCode != 0)
            {
                error = $"替换程序文件失败（退出码 {process.ExitCode}）";
                return false;
            }

            Log.Info($"更新已通过提权应用：{newExePath} → {currentExe}");
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            error = "已取消管理员授权，更新未应用";
            return false;
        }
        catch (Exception ex)
        {
            error = $"申请管理员权限失败：{ex.Message}";
            return false;
        }
        finally
        {
            TryDeleteFile(scriptPath);
        }
    }

    private static bool IsDirectoryWritable(string directory)
    {
        try
        {
            var probe = Path.Combine(directory, $".fluentusb-write-{Guid.NewGuid():N}");
            using (File.Create(probe, 1, FileOptions.DeleteOnClose))
            {
                // 能创建并自动删除即视为可写
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken token)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, token);
        return Convert.ToHexString(hash);
    }

    /// <summary>PowerShell 单引号字符串转义。</summary>
    private static string Quote(string value) => "'" + value.Replace("'", "''") + "'";

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex)
        {
            Log.Warn($"删除文件失败：{path}（{ex.Message}）");
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, true);
        }
        catch (Exception ex)
        {
            Log.Warn($"删除目录失败：{path}（{ex.Message}）");
        }
    }
}
