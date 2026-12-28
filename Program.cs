using Avalonia;
using FluentUSB.Models;
using FluentUSB.Services;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

namespace FluentUSB;

sealed class Program
{
    // 单实例互斥体：常驻程序被重复启动会产生多个托盘图标与重复弹窗
    private const string InstanceMutexName = @"Local\FluentUSB.SingleInstance";

    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        // 由「重新启动」拉起的新进程：先等旧实例完全退出，避免出现短暂双开
        WaitForPreviousInstance(args);

        // 更新后的首次启动健康检查：若上次启动未能完成初始化则自动回滚旧版本并重启
        if (UpdateDeploymentService.HandlePendingUpdateAtStartup(args))
            return;

        // 已启用 UIA 置顶并准备好 Program Files 里的已签名副本时，
        // 从便携路径启动也自动转启 UIA 副本，保证始终带着 UIA 令牌运行。
        SettingsStore.Load();
        if (!args.Any(arg => arg.Equals("--uia", StringComparison.OrdinalIgnoreCase))
            && SettingsStore.Current.ToastWindowLevel == ToastWindowLevel.UIAccess
            && UiaAccessService.InstalledCopyExists
            && !UiaAccessService.IsCurrentInstalledCopy)
        {
            try
            {
                var currentTime = File.GetLastWriteTimeUtc(Environment.ProcessPath!);
                var installedTime = File.GetLastWriteTimeUtc(UiaAccessService.InstalledExePath);
                if (installedTime >= currentTime)
                {
                    var argumentLine = string.Join(" ", args.Select(arg =>
                        arg.Contains(' ') ? $"\"{arg}\"" : arg));
                    if (UiaAccessService.StartInstalledCopy(argumentLine))
                    {
                        Log.Info("已启用 UIA 置顶，转启 Program Files 中的 UIA 副本");
                        return;
                    }
                }
                else
                {
                    Log.Warn("便携版比已安装的 UIA 副本更新，本次仍从便携路径启动；可在设置中重新准备 UIA 版本");
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"转启 UIA 副本失败：{ex.Message}");
            }
        }

        using var instanceMutex = new Mutex(true, InstanceMutexName, out var isFirstInstance);
        if (!isFirstInstance)
        {
            // 通知已运行的实例弹出提示窗口，自身随即退出（始终只有一个实例在运行）
            Log.Info(InstanceBridge.NotifyRunningInstance()
                ? "检测到已有实例在运行，已通知该实例弹出提示"
                : "检测到已有实例在运行，但通知失败，本次启动直接退出");
            return;
        }

        try
        {
            // UIA 副本默认会被系统放到高完整性级别，资源管理器拖放会被 UIPI 拦截；
            // 在保留 UIA 令牌的前提下降到中完整性，让文件拖入与拖入动画恢复正常。
            UiaAccessService.TryLowerToMediumIntegrity();

            // 上次自动更新可能留下 .old 程序与下载缓存，启动后尽早清理
            UpdateDeploymentService.CleanupAtStartup();

            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            Log.Error("应用异常退出", ex);
        }
    }

    /// <summary>解析 --relaunch &lt;pid&gt;：等待旧实例退出后再接管单实例互斥体。</summary>
    private static void WaitForPreviousInstance(string[] args)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (!args[i].Equals("--relaunch", StringComparison.OrdinalIgnoreCase))
                continue;

            if (!int.TryParse(args[i + 1], out var pid))
                return;

            if (!Process.TryGetProcessById(pid, out var previous))
            {
                // 旧实例已经退出，直接继续启动
                return;
            }

            using (previous)
            {
                try
                {
                    previous.WaitForExit(TimeSpan.FromSeconds(10));
                }
                catch (Exception ex)
                {
                    Log.Warn($"等待旧实例退出失败：{ex.Message}");
                }
            }

            return;
        }
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
#if DEBUG
            .WithDeveloperTools()
#endif
            .LogToTrace();
}
