using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentUSB.Models;

namespace FluentUSB.Services;

/// <summary>
/// 从 GitHub Releases 检查更新。
/// 频道判定：nightly 由 nightly.yml 注入构建标识与标签；Beta 为手动发布的 pre-release；其余为正式版。
/// </summary>
internal static class UpdateService
{
    public const string Repository = "MichaelRT-5012/FluentUSB";

    // 每页拉满 100 条并沿 Link 响应头继续翻页，避免较早的 Release 落到第一页之外后查不到。
    private const string ReleasesApi = $"https://api.github.com/repos/{Repository}/releases?per_page=100";

    // 最多翻 20 页（2000 条 Release），防止异常 Link 头导致无限翻页。
    private const int MaxReleasePages = 20;

    private static readonly HttpClient Http = CreateClient();

    /// <summary>当前运行的构建（只读取一次程序集信息）。</summary>
    public static RunningBuildInfo CurrentBuild { get; } = DetectCurrentBuild();

    /// <summary>最近一次成功的检查结果，设置页打开时可直接展示。</summary>
    public static UpdateCheckResult? LastResult { get; private set; }

    /// <summary>把设置里的频道偏好解析为实际检查的频道。</summary>
    public static ReleaseChannel ResolveChannel(UpdateChannelPreference preference) => preference switch
    {
        UpdateChannelPreference.Stable => ReleaseChannel.Stable,
        UpdateChannelPreference.Beta => ReleaseChannel.Beta,
        UpdateChannelPreference.Nightly => ReleaseChannel.Nightly,
        _ => CurrentBuild.Channel,
    };

    /// <summary>检查指定频道是否有比当前构建更新的版本。</summary>
    public static async Task<UpdateCheckResult> CheckAsync(ReleaseChannel channel, CancellationToken token = default)
    {
        var checkedAt = DateTimeOffset.Now;

        try
        {
            var releases = await FetchReleasesAsync(token);
            var latest = SelectLatest(releases, channel);

            // 彩蛋判定基于程序自身频道，而不是用户选择的检查频道
            var programLatest = SelectLatest(releases, CurrentBuild.Channel);
            // 彩蛋一：不区分频道，GitHub 上只要有一条 release 与当前版本号一致就不算“无对应版本”
            var hasCurrent = releases.Any(MatchesCurrentBuild);

            var result = new UpdateCheckResult
            {
                Success = true,
                Channel = channel,
                Latest = latest,
                IsNewer = latest is not null && IsNewer(latest),
                CheckedAt = checkedAt,
                HasReleaseForCurrentBuild = hasCurrent,
                ProgramChannelLatest = programLatest,
                CurrentBuildNewerThanChannel = programLatest is not null && IsCurrentNewerThan(programLatest),
            };

            LastResult = result;
            Log.Info(latest is null
                ? $"检查更新：{ReleaseChannelText.Of(channel)} 频道暂无发布版本"
                : $"检查更新：{ReleaseChannelText.Of(channel)} 频道最新 {latest.DisplayVersion}，"
                  + (result.IsNewer ? "有新版本" : "已是最新"));
            return result;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            Log.Warn("检查更新超时");
            return new UpdateCheckResult
            {
                Success = false,
                Error = "连接 GitHub 超时，请检查网络连接（如需要请开启代理）后重试",
                Channel = channel,
                CheckedAt = checkedAt,
            };
        }
        catch (Exception ex)
        {
            Log.Error("检查更新失败", ex);
            return new UpdateCheckResult
            {
                Success = false,
                Error = DescribeError(ex),
                Channel = channel,
                CheckedAt = checkedAt,
            };
        }
    }

    /// <summary>把网络异常翻译成用户能理解的提示。</summary>
    private static string DescribeError(Exception ex)
    {
        if (ex is HttpRequestException http)
        {
            if (http.InnerException is System.Net.Sockets.SocketException socket)
            {
                return socket.SocketErrorCode == System.Net.Sockets.SocketError.HostNotFound
                    ? "无法解析 github.com，请检查网络或 DNS 设置"
                    : "无法连接 GitHub，请检查网络连接（如需要请开启代理）后重试";
            }

            return string.IsNullOrWhiteSpace(http.Message) ? "无法连接 GitHub，请稍后重试" : http.Message;
        }

        return ex.Message;
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("FluentUSB", "1.0"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    private static async Task<List<ReleaseInfo>> FetchReleasesAsync(CancellationToken token)
    {
        var releases = new List<ReleaseInfo>();
        string? nextUrl = ReleasesApi;

        for (var page = 0; nextUrl is not null && page < MaxReleasePages; page++)
        {
            using var response = await Http.GetAsync(nextUrl, token);
            if (!response.IsSuccessStatusCode)
            {
                // 403 多半是未认证请求触发了 API 限流
                throw new HttpRequestException(response.StatusCode switch
                {
                    System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.TooManyRequests
                        => "GitHub API 请求过于频繁，请稍后再试",
                    System.Net.HttpStatusCode.NotFound => "GitHub 上未找到该仓库的 Release 列表",
                    >= System.Net.HttpStatusCode.InternalServerError
                        => $"GitHub 服务暂时不可用（{(int)response.StatusCode}），请稍后重试",
                    _ => $"GitHub 返回 {(int)response.StatusCode}",
                });
            }

            await using (var stream = await response.Content.ReadAsStreamAsync(token))
            using (var document = await JsonDocument.ParseAsync(stream, cancellationToken: token))
            {
                foreach (var item in document.RootElement.EnumerateArray())
                {
                    var release = ParseRelease(item);
                    if (release is not null)
                        releases.Add(release);
                }
            }

            nextUrl = GetNextPageUrl(response);
        }

        return releases;
    }

    /// <summary>
    /// 解析 GitHub 分页响应头 Link 中的 rel="next" 地址；
    /// 只接受 https://api.github.com 下的链接，避免跟随异常响应头跳转到其他主机。
    /// </summary>
    private static string? GetNextPageUrl(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Link", out var headerValues))
            return null;

        foreach (var headerValue in headerValues)
        {
            foreach (var part in headerValue.Split(','))
            {
                var segments = part.Split(';');
                if (segments.Length < 2)
                    continue;

                var target = segments[0].Trim();
                if (target.Length < 3 || target[0] != '<' || target[^1] != '>')
                    continue;

                var isNext = segments.Skip(1).Any(segment =>
                    segment.Trim().Equals("rel=\"next\"", StringComparison.OrdinalIgnoreCase));
                if (!isNext)
                    continue;

                var url = target[1..^1];
                if (Uri.TryCreate(url, UriKind.Absolute, out var uri)
                    && uri.Scheme == Uri.UriSchemeHttps
                    && uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase))
                {
                    return url;
                }
            }
        }

        return null;
    }

    private static ReleaseInfo? ParseRelease(JsonElement item)
    {
        if (item.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True)
            return null;

        var tag = ReadString(item, "tag_name");
        if (string.IsNullOrWhiteSpace(tag))
            return null;

        var name = ReadString(item, "name");
        var prerelease = item.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True;
        var isNightly = tag.StartsWith("Nightly", StringComparison.OrdinalIgnoreCase)
                        || name.StartsWith("Nightly", StringComparison.OrdinalIgnoreCase);

        var channel = isNightly
            ? ReleaseChannel.Nightly
            : prerelease ? ReleaseChannel.Beta : ReleaseChannel.Stable;

        var publishedAt = DateTimeOffset.TryParse(
            ReadString(item, "published_at"), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var published)
            ? published
            : DateTimeOffset.MinValue;

        return new ReleaseInfo
        {
            Tag = tag,
            Name = string.IsNullOrWhiteSpace(name) ? tag : name,
            Notes = ReadString(item, "body"),
            PageUrl = ReadString(item, "html_url"),
            Channel = channel,
            PublishedAt = publishedAt,
            DisplayVersion = channel == ReleaseChannel.Nightly ? tag : TrimTagPrefix(tag),
            Assets = ParseAssets(item),
        };
    }

    private static IReadOnlyList<ReleaseAsset> ParseAssets(JsonElement item)
    {
        if (!item.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            return [];

        var result = new List<ReleaseAsset>();
        foreach (var asset in assets.EnumerateArray())
        {
            var name = ReadString(asset, "name");
            if (string.IsNullOrWhiteSpace(name))
                continue;

            var digest = ReadString(asset, "digest");
            if (digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                digest = digest["sha256:".Length..];

            result.Add(new ReleaseAsset
            {
                Name = name,
                DownloadUrl = ReadString(asset, "browser_download_url"),
                Size = asset.TryGetProperty("size", out var size) && size.TryGetInt64(out var bytes) ? bytes : 0,
                Sha256 = string.IsNullOrWhiteSpace(digest) ? null : digest,
            });
        }

        return result;
    }

    /// <summary>当前进程对应的 Windows RID。</summary>
    public static string CurrentRuntimeIdentifier => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X86 => "win-x86",
        Architecture.Arm64 => "win-arm64",
        _ => "win-x64",
    };

    /// <summary>
    /// 按当前架构挑选要下载的 exe：约定命名 FluentUSB-&lt;tag&gt;-&lt;rid&gt;.exe，
    /// 也兼容只包含 RID 的写法。
    /// </summary>
    public static ReleaseAsset? FindCurrentAsset(ReleaseInfo release)
    {
        var rid = CurrentRuntimeIdentifier;

        var bySuffix = release.Assets.FirstOrDefault(asset =>
            asset.Name.EndsWith($"-{rid}.exe", StringComparison.OrdinalIgnoreCase));
        if (bySuffix is not null)
            return bySuffix;

        return release.Assets.FirstOrDefault(asset =>
            asset.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            && asset.Name.Contains(rid, StringComparison.OrdinalIgnoreCase));
    }

    private static string ReadString(JsonElement item, string property) =>
        item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    /// <summary>去掉标签的 v 前缀，用于展示版本号。</summary>
    private static string TrimTagPrefix(string tag)
    {
        var text = tag.Trim();
        return text.Length > 1 && (text[0] is 'v' or 'V') ? text[1..] : text;
    }

    /// <summary>该频道下最新的 release：Beta 频道同时包含正式版，Nightly 只看自动构建。</summary>
    private static ReleaseInfo? SelectLatest(List<ReleaseInfo> releases, ReleaseChannel channel)
    {
        var candidates = channel switch
        {
            ReleaseChannel.Beta => releases.Where(r => r.Channel is ReleaseChannel.Beta or ReleaseChannel.Stable),
            _ => releases.Where(r => r.Channel == channel),
        };

        ReleaseInfo? best = null;
        foreach (var candidate in candidates)
        {
            if (best is null || CompareReleases(candidate, best) > 0)
                best = candidate;
        }

        return best;
    }

    /// <summary>比较两个 release 的新旧：Nightly 按标签时间，其余按语义版本。</summary>
    private static int CompareReleases(ReleaseInfo left, ReleaseInfo right)
    {
        if (left.Channel == ReleaseChannel.Nightly && right.Channel == ReleaseChannel.Nightly)
        {
            var leftTime = ParseNightlyTime(left.Tag) ?? left.PublishedAt;
            var rightTime = ParseNightlyTime(right.Tag) ?? right.PublishedAt;
            return leftTime.CompareTo(rightTime);
        }

        if (TryParseVersion(left.Tag, out var leftVersion, out var leftPre)
            && TryParseVersion(right.Tag, out var rightVersion, out var rightPre))
        {
            var compare = CompareVersions(leftVersion, leftPre, rightVersion, rightPre);
            if (compare != 0)
                return compare;
        }

        // 版本相同（或解析失败）时以发布时间兜底
        return left.PublishedAt.CompareTo(right.PublishedAt);
    }

    /// <summary>候选 release 是否比当前运行的构建更新。</summary>
    private static bool IsNewer(ReleaseInfo latest)
    {
        var current = CurrentBuild;

        if (latest.Channel == ReleaseChannel.Nightly)
        {
            var latestTime = ParseNightlyTime(latest.Tag) ?? latest.PublishedAt;
            var currentTime = current.Channel == ReleaseChannel.Nightly
                ? current.NightlyTime ?? current.InstalledAt
                : current.InstalledAt;
            return latestTime > currentTime;
        }

        if (!TryParseVersion(latest.Tag, out var version, out var preRelease))
            return false;

        return CompareVersions(version, preRelease, current.Version, current.PreRelease) > 0;
    }

    /// <summary>程序自身频道的最新 release 是否比当前构建还旧。</summary>
    private static bool IsCurrentNewerThan(ReleaseInfo release)
    {
        var current = CurrentBuild;

        if (release.Channel == ReleaseChannel.Nightly)
        {
            var releaseTime = ParseNightlyTime(release.Tag) ?? release.PublishedAt;
            var currentTime = current.NightlyTime ?? current.InstalledAt;
            return currentTime > releaseTime;
        }

        if (!TryParseVersion(release.Tag, out var version, out var preRelease))
            return false;

        return CompareVersions(current.Version, current.PreRelease, version, preRelease) > 0;
    }

    /// <summary>该 release 是否与当前运行的构建版本号完全一致。</summary>
    private static bool MatchesCurrentBuild(ReleaseInfo release)
    {
        var current = CurrentBuild;

        if (current.Channel == ReleaseChannel.Nightly)
        {
            // nightly 用构建时注入的标签精确匹配
            return !string.IsNullOrEmpty(current.NightlyTag)
                   && string.Equals(release.Tag, current.NightlyTag, StringComparison.OrdinalIgnoreCase);
        }

        if (!TryParseVersion(release.Tag, out var version, out var preRelease))
            return false;

        return CompareVersions(version, preRelease, current.Version, current.PreRelease) == 0;
    }

    private static RunningBuildInfo DetectCurrentBuild()
    {
        var assembly = typeof(UpdateService).Assembly;
        var channelMetadata = ReadMetadata(assembly, "FluentUSB.Channel");
        var buildTag = ReadMetadata(assembly, "FluentUSB.BuildTag");

        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;

        if (string.IsNullOrWhiteSpace(informational))
            informational = assembly.GetName().Version?.ToString() ?? "0.0.0";

        // 去掉 +提交号 之类的构建元数据
        var plus = informational.IndexOf('+');
        if (plus >= 0)
            informational = informational[..plus];

        TryParseVersion(informational, out var version, out var preRelease);

        var channel = channelMetadata?.ToLowerInvariant() switch
        {
            "nightly" => ReleaseChannel.Nightly,
            "beta" => ReleaseChannel.Beta,
            "stable" => ReleaseChannel.Stable,
            _ => string.IsNullOrEmpty(preRelease) ? ReleaseChannel.Stable : ReleaseChannel.Beta,
        };

        var nightlyTag = channel == ReleaseChannel.Nightly ? buildTag : null;
        var display = channel == ReleaseChannel.Nightly
            ? nightlyTag ?? $"{informational} (nightly)"
            : informational;

        return new RunningBuildInfo
        {
            Version = version,
            PreRelease = preRelease,
            Channel = channel,
            NightlyTag = nightlyTag,
            NightlyTime = nightlyTag is null ? null : ParseNightlyTime(nightlyTag),
            InstalledAt = GetInstalledAt(),
            DisplayVersion = display,
        };
    }

    private static string? ReadMetadata(Assembly assembly, string key)
    {
        foreach (var attribute in assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (attribute.Key == key && !string.IsNullOrWhiteSpace(attribute.Value))
                return attribute.Value;
        }

        return null;
    }

    private static DateTimeOffset GetInstalledAt()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
                return new DateTimeOffset(File.GetLastWriteTime(exe));
        }
        catch (Exception ex)
        {
            Log.Warn($"读取程序构建时间失败：{ex.Message}");
        }

        return DateTimeOffset.MinValue;
    }

    /// <summary>
    /// 解析标签里的版本：支持 v0.2.0、0.2.0-beta.1、0.2.0-rc.1+sha 等写法。
    /// </summary>
    private static bool TryParseVersion(string tag, out Version version, out string? preRelease)
    {
        version = new Version(0, 0, 0);
        preRelease = null;

        var text = tag.Trim();
        if (text.StartsWith('v') || text.StartsWith('V'))
            text = text[1..];

        var plus = text.IndexOf('+');
        if (plus >= 0)
            text = text[..plus];

        var dash = text.IndexOf('-');
        if (dash >= 0)
        {
            preRelease = text[(dash + 1)..];
            text = text[..dash];
        }

        var parts = text.Split('.');
        if (parts.Length < 2
            || !int.TryParse(parts[0], out var major)
            || !int.TryParse(parts[1], out var minor))
        {
            return false;
        }

        var patch = 0;
        if (parts.Length > 2 && !int.TryParse(parts[2], out patch))
            return false;

        version = new Version(major, minor, patch);
        return true;
    }

    /// <summary>语义版本比较：主体版本一致时，正式版大于预发布版，预发布段按段比较。</summary>
    private static int CompareVersions(Version left, string? leftPre, Version right, string? rightPre)
    {
        var compare = Normalize(left).CompareTo(Normalize(right));
        if (compare != 0)
            return compare;

        if (string.IsNullOrEmpty(leftPre) && string.IsNullOrEmpty(rightPre))
            return 0;

        if (string.IsNullOrEmpty(leftPre))
            return 1;

        if (string.IsNullOrEmpty(rightPre))
            return -1;

        return ComparePreRelease(leftPre, rightPre);
    }

    private static Version Normalize(Version version) =>
        new(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));

    private static int ComparePreRelease(string left, string right)
    {
        var leftParts = left.Split('.');
        var rightParts = right.Split('.');
        var length = Math.Min(leftParts.Length, rightParts.Length);

        for (var i = 0; i < length; i++)
        {
            var leftIsNumber = int.TryParse(leftParts[i], out var leftNumber);
            var rightIsNumber = int.TryParse(rightParts[i], out var rightNumber);

            int compare;
            if (leftIsNumber && rightIsNumber)
                compare = leftNumber.CompareTo(rightNumber);
            else if (leftIsNumber)
                compare = -1; // 数字标识的优先级低于字母标识
            else if (rightIsNumber)
                compare = 1;
            else
                compare = string.Compare(leftParts[i], rightParts[i], StringComparison.OrdinalIgnoreCase);

            if (compare != 0)
                return compare;
        }

        return leftParts.Length.CompareTo(rightParts.Length);
    }

    /// <summary>解析 nightly 标签里的时间：Nightly-yyyy-MM-dd 或 Nightly-yyyy-MM-dd-HHmm。</summary>
    private static DateTimeOffset? ParseNightlyTime(string tag)
    {
        const string prefix = "Nightly-";
        var start = tag.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
            return null;

        // 兼容 Nightly-yyyy-MM-dd、Nightly-yyyy-MM-dd-HHmm 以及带短 SHA 后缀的写法
        var parts = tag[(start + prefix.Length)..].Trim().Split('-');
        if (parts.Length < 3)
            return null;

        if (!DateTime.TryParseExact($"{parts[0]}-{parts[1]}-{parts[2]}", "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            return null;
        }

        if (parts.Length > 3
            && parts[3].Length == 4
            && int.TryParse(parts[3], out var clock)
            && clock / 100 < 24
            && clock % 100 < 60)
        {
            date = date.AddHours(clock / 100).AddMinutes(clock % 100);
        }

        try
        {
            // nightly 标签中的时间由工作流按北京时间生成，不能按本机时区解析
            return new DateTimeOffset(date, TimeSpan.FromHours(8));
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }
}
