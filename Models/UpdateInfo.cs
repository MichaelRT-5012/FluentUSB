using System;

namespace FluentUSB.Models;

/// <summary>发布频道。</summary>
public enum ReleaseChannel
{
    /// <summary>正式版（非预发布）。</summary>
    Stable,

    /// <summary>手动发布的预发布版本（Beta）。</summary>
    Beta,

    /// <summary>nightly.yml 自动构建的版本，标签以 Nightly 开头。</summary>
    Nightly,
}

/// <summary>设置里的更新频道偏好，Auto 表示跟随当前构建的频道。</summary>
public enum UpdateChannelPreference
{
    Auto,
    Stable,
    Beta,
    Nightly,
}

/// <summary>release 里的一个下载资产。</summary>
public sealed class ReleaseAsset
{
    public string Name { get; init; } = string.Empty;

    public string DownloadUrl { get; init; } = string.Empty;

    public long Size { get; init; }

    /// <summary>GitHub 提供的 SHA-256（十六进制）；较早的资产可能为空。</summary>
    public string? Sha256 { get; init; }
}

/// <summary>GitHub 上的一个 release。</summary>
public sealed class ReleaseInfo
{
    public string Tag { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;

    /// <summary>release 正文（Markdown）。</summary>
    public string Notes { get; init; } = string.Empty;

    /// <summary>release 页面地址。</summary>
    public string PageUrl { get; init; } = string.Empty;

    public ReleaseChannel Channel { get; init; } = ReleaseChannel.Stable;

    public DateTimeOffset PublishedAt { get; init; }

    /// <summary>展示用版本：正式版/Beta 去掉 v 前缀，Nightly 保留完整标签。</summary>
    public string DisplayVersion { get; init; } = string.Empty;

    /// <summary>release 附带的下载资产。</summary>
    public System.Collections.Generic.IReadOnlyList<ReleaseAsset> Assets { get; init; } = [];

    public string ChannelText => ReleaseChannelText.Of(Channel);
}

/// <summary>当前运行的构建信息（频道与 nightly 标签由构建过程注入）。</summary>
public sealed class RunningBuildInfo
{
    public Version Version { get; init; } = new(0, 0, 0);

    /// <summary>预发布标识（如 beta.1），正式版为空。</summary>
    public string? PreRelease { get; init; }

    public ReleaseChannel Channel { get; init; } = ReleaseChannel.Stable;

    /// <summary>nightly 构建注入的释放标签（如 Nightly-2026-12-12-1717）。</summary>
    public string? NightlyTag { get; init; }

    public DateTimeOffset? NightlyTime { get; init; }

    /// <summary>当前可执行文件的构建时间，用于无标签时比较 nightly。</summary>
    public DateTimeOffset InstalledAt { get; init; }

    public string DisplayVersion { get; init; } = "0.0.0";

    public string ChannelText => ReleaseChannelText.Of(Channel);
}

/// <summary>一次检查更新的结果。</summary>
public sealed class UpdateCheckResult
{
    public bool Success { get; init; }

    public string? Error { get; init; }

    /// <summary>本次检查使用的频道。</summary>
    public ReleaseChannel Channel { get; init; }

    /// <summary>该频道下最新的 release；频道没有发布时为 null。</summary>
    public ReleaseInfo? Latest { get; init; }

    /// <summary>Latest 是否比当前运行的构建更新。</summary>
    public bool IsNewer { get; init; }

    public DateTimeOffset CheckedAt { get; init; } = DateTimeOffset.Now;

    /// <summary>GitHub 上（不区分频道）是否存在与当前版本号完全一致的 release。</summary>
    public bool HasReleaseForCurrentBuild { get; init; } = true;

    /// <summary>程序自身频道的最新 release（用于识别“版本走得比发布还快”）。</summary>
    public ReleaseInfo? ProgramChannelLatest { get; init; }

    /// <summary>当前构建是否比程序自身频道的最新 release 还新。</summary>
    public bool CurrentBuildNewerThanChannel { get; init; }
}

/// <summary>频道的中文文案。</summary>
internal static class ReleaseChannelText
{
    public static string Of(ReleaseChannel channel) => channel switch
    {
        ReleaseChannel.Nightly => "Nightly",
        ReleaseChannel.Beta => "Beta",
        _ => "正式版",
    };
}
