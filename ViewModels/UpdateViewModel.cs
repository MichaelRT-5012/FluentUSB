using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FluentUSB.Models;
using FluentUSB.Services;

namespace FluentUSB.ViewModels;

/// <summary>
/// 设置页「更新」分类：展示当前构建、手动检查 GitHub Releases，
/// 并按正式版 / Beta / Nightly 三个频道比较版本。
/// </summary>
public partial class UpdateViewModel : ObservableObject
{
    private readonly RunningBuildInfo _current = UpdateService.CurrentBuild;
    private bool _synchronizing;
    private string? _releaseUrl;
    private ReleaseInfo? _latest;
    private ReleaseInfo? _channelLatest;

    public UpdateViewModel()
    {
        var settings = SettingsStore.Current;
        _autoCheckOnStartup = settings.CheckUpdatesOnStartup;
        _channelIndex = (int)settings.UpdateChannel;
        ApplyResult(UpdateService.LastResult);
    }

    /// <summary>当前运行版本的展示文本（nightly 为构建标签）。</summary>
    public string CurrentVersionText => _current.DisplayVersion;

    /// <summary>当前运行构建所属的频道。</summary>
    public string CurrentChannelText => _current.ChannelText;

    /// <summary>启动时是否自动检查更新。</summary>
    [ObservableProperty]
    private bool _autoCheckOnStartup;

    /// <summary>更新频道：0 自动 / 1 正式版 / 2 Beta / 3 Nightly。</summary>
    [ObservableProperty]
    private int _channelIndex;

    [ObservableProperty]
    private bool _isChecking;

    /// <summary>是否展示检查结果卡片。</summary>
    [ObservableProperty]
    private bool _hasResult;

    [ObservableProperty]
    private bool _isUpdateAvailable;

    [ObservableProperty]
    private bool _isFailed;

    [ObservableProperty]
    private bool _isUpToDate;

    /// <summary>正在下载更新包。</summary>
    [ObservableProperty]
    private bool _isDownloading;

    /// <summary>下载进度（0 ~ 100）。</summary>
    [ObservableProperty]
    private double _downloadProgress;

    /// <summary>更新已替换到程序目录，等待用户重启生效。</summary>
    [ObservableProperty]
    private bool _isUpdateReady;

    /// <summary>GitHub 上（任何频道）都没有与当前版本号对应的 release（彩蛋一）。</summary>
    [ObservableProperty]
    private bool _isPrehistoric;

    /// <summary>当前版本比程序所在频道的最新版本还新（彩蛋二）。</summary>
    [ObservableProperty]
    private bool _isAheadOfChannel;

    [ObservableProperty]
    private string _statusText = "尚未检查更新";

    [ObservableProperty]
    private string _statusDetail = string.Empty;

    [ObservableProperty]
    private string _releaseNotes = string.Empty;

    [ObservableProperty]
    private string _checkButtonText = "检查更新";

    [ObservableProperty]
    private string _lastCheckedText = string.Empty;

    /// <summary>选择 Beta 频道时的风险提示。</summary>
    public bool ShowBetaWarning => ChannelIndex == (int)UpdateChannelPreference.Beta;

    /// <summary>选择 Nightly 频道时的风险提示。</summary>
    public bool ShowNightlyWarning => ChannelIndex == (int)UpdateChannelPreference.Nightly;

    public string ChannelDescription => (UpdateChannelPreference)ChannelIndex switch
    {
        UpdateChannelPreference.Stable => "只检查正式版发布",
        UpdateChannelPreference.Beta => "检查正式版与 Beta 预发布",
        UpdateChannelPreference.Nightly => "检查自动构建的 Nightly 版本",
        _ => $"跟随当前构建（{_current.ChannelText}）",
    };

    /// <summary>可以开始下载安装：有新版本且不在下载/待重启状态。</summary>
    public bool CanInstall => IsUpdateAvailable && !IsDownloading && !IsUpdateReady;

    /// <summary>可以点击检查更新：不在检查或下载过程中。</summary>
    public bool CanCheck => !IsChecking && !IsDownloading;

    /// <summary>可以强制更新到所选频道的最新版本（彩蛋一）。</summary>
    public bool CanForceInstall => IsPrehistoric && _channelLatest is not null && !IsDownloading && !IsUpdateReady;

    /// <summary>彩蛋二下方绿色文字的文案；有可用更新时补一句提示。</summary>
    public string AheadOfChannelMessage => IsUpdateAvailable
        ? "您的版本比所在频道的最新版本还新，如果您认为这是开发者的问题，请反馈给开发者。您仍可选择更新到最新版本"
        : "您的版本比所在频道的最新版本还新，如果您认为这是开发者的问题，请反馈给开发者";

    partial void OnIsUpdateAvailableChanged(bool value)
    {
        OnPropertyChanged(nameof(CanInstall));
        OnPropertyChanged(nameof(AheadOfChannelMessage));
    }

    partial void OnIsCheckingChanged(bool value) => OnPropertyChanged(nameof(CanCheck));

    partial void OnIsPrehistoricChanged(bool value) => OnPropertyChanged(nameof(CanForceInstall));

    partial void OnIsDownloadingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanInstall));
        OnPropertyChanged(nameof(CanCheck));
        OnPropertyChanged(nameof(CanForceInstall));
    }

    partial void OnIsUpdateReadyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanInstall));
        OnPropertyChanged(nameof(CanForceInstall));
    }

    partial void OnAutoCheckOnStartupChanged(bool value)
    {
        if (_synchronizing)
            return;

        SettingsStore.Current.CheckUpdatesOnStartup = value;
        SettingsStore.NotifyGeneral();
    }

    partial void OnChannelIndexChanged(int value)
    {
        OnPropertyChanged(nameof(ChannelDescription));
        OnPropertyChanged(nameof(ShowBetaWarning));
        OnPropertyChanged(nameof(ShowNightlyWarning));

        if (_synchronizing || !Enum.IsDefined(typeof(UpdateChannelPreference), value))
            return;

        SettingsStore.Current.UpdateChannel = (UpdateChannelPreference)value;
        SettingsStore.NotifyGeneral();
    }

    /// <summary>设置被恢复默认后，把界面开关同步回新的设置对象。</summary>
    internal void ReloadFromSettings()
    {
        var settings = SettingsStore.Current;

        _synchronizing = true;
        AutoCheckOnStartup = settings.CheckUpdatesOnStartup;
        ChannelIndex = (int)settings.UpdateChannel;
        _synchronizing = false;

        OnPropertyChanged(nameof(ChannelDescription));
        OnPropertyChanged(nameof(ShowBetaWarning));
        OnPropertyChanged(nameof(ShowNightlyWarning));
    }

    [RelayCommand]
    private async Task CheckAsync()
    {
        if (IsChecking)
            return;

        IsChecking = true;
        HasResult = true;
        IsUpdateAvailable = false;
        IsFailed = false;
        IsUpToDate = false;
        CheckButtonText = "正在检查…";
        StatusText = "正在检查更新…";
        StatusDetail = $"频道：{ReleaseChannelText.Of(UpdateService.ResolveChannel((UpdateChannelPreference)ChannelIndex))}";
        ReleaseNotes = string.Empty;
        LastCheckedText = string.Empty;
        _releaseUrl = null;
        _latest = null;
        _channelLatest = null;
        IsPrehistoric = false;
        IsAheadOfChannel = false;

        try
        {
            var channel = UpdateService.ResolveChannel((UpdateChannelPreference)ChannelIndex);
            ApplyResult(await UpdateService.CheckAsync(channel));
        }
        finally
        {
            IsChecking = false;
            CheckButtonText = "检查更新";
        }
    }

    /// <summary>
    /// 下载更新包、校验并替换当前程序；完成后由用户确认重启生效。
    /// 程序目录不可写时会弹出 UAC，由提权进程完成替换。
    /// </summary>
    [RelayCommand]
    private async Task InstallUpdateAsync()
    {
        if (_latest is null || !CanInstall)
            return;

        await DownloadAndApplyAsync(_latest);
    }

    /// <summary>彩蛋一：忽略版本比较，强制更新到所选频道的最新版本。</summary>
    [RelayCommand]
    private async Task ForceInstallUpdateAsync()
    {
        if (_channelLatest is null || IsDownloading || IsUpdateReady)
            return;

        await DownloadAndApplyAsync(_channelLatest);
    }

    private async Task DownloadAndApplyAsync(ReleaseInfo release)
    {
        var asset = UpdateService.FindCurrentAsset(release);
        if (asset is null)
        {
            IsFailed = true;
            StatusText = "安装更新失败";
            StatusDetail = $"该版本没有适用于 {UpdateService.CurrentRuntimeIdentifier} 的安装包";
            return;
        }

        IsDownloading = true;
        IsFailed = false;
        DownloadProgress = 0;
        StatusText = "正在下载更新…";
        StatusDetail = "正在准备下载";

        var stopwatch = Stopwatch.StartNew();
        long lastReceived = 0;
        var lastPercent = -1.0;
        var progress = new Progress<UpdateDownloadProgress>(value =>
        {
            DownloadProgress = value.Percent;
            if (Math.Abs(value.Percent - lastPercent) < 0.5 && value.Received != value.Total)
                return;

            lastPercent = value.Percent;

            // 计算实时速度，让长下载有可感知的反馈
            var elapsed = stopwatch.Elapsed.TotalSeconds;
            var speed = elapsed > 0.2 ? (value.Received - lastReceived) / elapsed : 0;
            lastReceived = value.Received;
            stopwatch.Restart();

            StatusText = $"正在下载更新… {value.Percent:0}%";
            StatusDetail = speed > 0
                ? $"{FormatSize(value.Received)} / {FormatSize(value.Total)} · {FormatSize((long)speed)}/s"
                : $"{FormatSize(value.Received)} / {FormatSize(value.Total)}";
        });

        try
        {
            var file = await UpdateDeploymentService.DownloadAsync(asset, progress);

            StatusText = "正在安装更新…";
            StatusDetail = "替换程序文件";
            DownloadProgress = 100;

            var (applied, error) = await Task.Run(() =>
            {
                var ok = UpdateDeploymentService.TryApply(file, out var message);
                return (ok, message);
            });

            if (!applied)
            {
                IsFailed = true;
                StatusText = "安装更新失败";
                StatusDetail = error;
                return;
            }

            IsUpdateReady = true;
            StatusText = "更新已就绪";
            StatusDetail = $"{release.DisplayVersion} 已替换到程序目录，重启后生效";
        }
        catch (Exception ex)
        {
            Log.Error("下载或安装更新失败", ex);
            IsFailed = true;
            StatusText = "下载更新失败";
            StatusDetail = ex.Message;
        }
        finally
        {
            IsDownloading = false;
        }
    }

    /// <summary>重启程序以应用已替换的更新。</summary>
    [RelayCommand]
    private void RestartToApply() => (Application.Current as App)?.RestartApplication();

    /// <summary>打开 release 的发行说明页面。</summary>
    [RelayCommand]
    private void OpenReleasePage() => OpenUrl(_releaseUrl);

    private void ApplyResult(UpdateCheckResult? result)
    {
        IsPrehistoric = false;
        IsAheadOfChannel = false;
        _channelLatest = null;
        OnPropertyChanged(nameof(CanForceInstall));

        if (result is null)
        {
            HasResult = false;
            StatusText = "尚未检查更新";
            StatusDetail = $"当前版本 {CurrentVersionText}（{CurrentChannelText}）";
            return;
        }

        HasResult = true;
        LastCheckedText = $"上次检查 {result.CheckedAt:MM-dd HH:mm}";

        if (!result.Success)
        {
            IsFailed = true;
            IsUpdateAvailable = false;
            IsUpToDate = false;
            StatusText = "检查更新失败";
            StatusDetail = result.Error ?? "请稍后重试";
            return;
        }

        _channelLatest = result.Latest;
        _releaseUrl = result.Latest?.PageUrl;

        // 彩蛋一不区分频道；彩蛋二看程序自身频道的最新版本
        IsPrehistoric = !result.HasReleaseForCurrentBuild;
        IsAheadOfChannel = !IsPrehistoric && result.CurrentBuildNewerThanChannel;
        OnPropertyChanged(nameof(CanForceInstall));

        var latest = result.Latest;
        IsFailed = false;

        // 彩蛋一：GitHub 上（任何频道）都没有与当前版本号对应的 release
        if (IsPrehistoric)
        {
            IsUpdateAvailable = false;
            IsUpToDate = false;
            ReleaseNotes = string.Empty;
            _latest = null;
            StatusText = "前无古人，后无来者";
            StatusDetail = "您的版本在GitHub中没有对应的release，这可能是开发者的失误，请您反馈给开发者，"
                           + "同时，您也可以选择强制更新到所选频道的最新版本";
            return;
        }

        if (latest is null)
        {
            IsUpdateAvailable = false;
            _latest = null;
            IsUpToDate = !IsAheadOfChannel;
            ReleaseNotes = string.Empty;
            StatusText = IsAheadOfChannel ? "只有更新，没有最新" : "当前已是最新版本";
            StatusDetail = IsAheadOfChannel
                ? string.Empty
                : $"当前版本 {CurrentVersionText}（{_current.ChannelText}） · "
                  + $"频道 {ReleaseChannelText.Of(result.Channel)}";
            return;
        }

        if (result.IsNewer)
        {
            // 彩蛋二与可更新状态冲突时：保留“发现新版本”和更新流程，只在下方显示绿色提示
            IsUpToDate = false;
            IsUpdateAvailable = true;
            StatusText = $"发现新版本 {latest.DisplayVersion}";
            StatusDetail = $"当前 {CurrentVersionText}（{_current.ChannelText}） · "
                           + $"最新 {latest.DisplayVersion}（{latest.ChannelText}） · "
                           + $"发布于 {latest.PublishedAt:yyyy-MM-dd}";
            ReleaseNotes = TrimNotes(latest.Notes);
            _latest = latest;
            return;
        }

        IsUpdateAvailable = false;
        _latest = null;
        ReleaseNotes = string.Empty;

        if (IsAheadOfChannel)
        {
            IsUpToDate = false;
            StatusText = "只有更新，没有最新";
            StatusDetail = string.Empty;
            return;
        }

        IsUpToDate = true;
        StatusText = "当前已是最新版本";
        StatusDetail = $"频道 {ReleaseChannelText.Of(result.Channel)} · "
                       + $"最新 {latest.DisplayVersion} · 发布于 {latest.PublishedAt:yyyy-MM-dd}";
    }

    private static readonly Regex HtmlCommentRegex = new(@"<!--[\s\S]*?-->", RegexOptions.Compiled);
    private static readonly Regex HtmlBlockRegex = new(@"<(script|style)\b[^>]*>[\s\S]*?</\1\s*>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex HtmlLineBreakRegex = new(@"<br\s*/?>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex HtmlTagRegex = new(@"</?[a-zA-Z][^>]*>", RegexOptions.Compiled);
    private static readonly Regex MarkdownImageRegex = new(@"!\[([^\]]*)\]\([^)]*\)", RegexOptions.Compiled);
    private static readonly Regex MarkdownLinkRegex = new(@"\[([^\]]+)\]\([^)]*\)", RegexOptions.Compiled);
    private static readonly Regex AutolinkRegex = new(@"<https?://[^>]+>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex LineMarkerRegex = new(@"^(?:(?:#{1,6}|>)\s*|[-*+]\s+)+", RegexOptions.Compiled);
    private static readonly Regex TaskMarkerRegex = new(@"^\[[ xX]\]\s+", RegexOptions.Compiled);
    private static readonly Regex HorizontalRuleRegex = new(@"^(?:[-*_]\s*){3,}$", RegexOptions.Compiled);
    private static readonly Regex GitHubAlertRegex = new(@"^\[![A-Za-z]+\]$", RegexOptions.Compiled);
    private static readonly Regex MultiSpaceRegex = new(@"[ \t]{2,}", RegexOptions.Compiled);

    /// <summary>
    /// 把 release 正文压缩成一段可读摘要：去掉 HTML 标签/注释/图片、Markdown 链接与修饰符、标题和列表符号。
    /// </summary>
    private static string TrimNotes(string notes)
    {
        if (string.IsNullOrWhiteSpace(notes))
            return string.Empty;

        var text = notes.Replace("\r\n", "\n").Replace('\r', '\n');

        // 先去掉 HTML 注释、script/style 内容与标签，保留标签内文字；<br> 转为换行。
        text = HtmlCommentRegex.Replace(text, " ");
        text = HtmlBlockRegex.Replace(text, " ");
        text = HtmlLineBreakRegex.Replace(text, "\n");
        text = HtmlTagRegex.Replace(text, " ");
        text = WebUtility.HtmlDecode(text).Replace('\u00A0', ' ');

        // Markdown 图片只保留 alt 文本，链接只保留文字，自动链接直接去掉。
        text = MarkdownImageRegex.Replace(text, "$1");
        text = MarkdownLinkRegex.Replace(text, "$1");
        text = AutolinkRegex.Replace(text, " ");

        var lines = text
            .Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && !HorizontalRuleRegex.IsMatch(line))
            .Select(line => LineMarkerRegex.Replace(line, string.Empty))
            .Select(line => TaskMarkerRegex.Replace(line, string.Empty))
            .Select(line => GitHubAlertRegex.Replace(line, string.Empty))
            .Select(line => line.Replace("**", string.Empty)
                .Replace("__", string.Empty)
                .Replace("~~", string.Empty)
                .Replace("`", string.Empty))
            .Select(line => MultiSpaceRegex.Replace(line, " ").Trim())
            .Where(line => line.Length > 0);

        var summary = string.Join('\n', lines);
        return summary.Length <= 320 ? summary : summary[..320] + "…";
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.00} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.0} MB",
        >= 1L << 10 => $"{bytes / (double)(1L << 10):0} KB",
        _ => $"{bytes} B",
    };

    private static void OpenUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return;

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Error($"打开链接失败：{url}", ex);
        }
    }
}
