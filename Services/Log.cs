using System;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;

namespace FluentUSB.Services;

/// <summary>
/// 极简文件日志：写入 %AppData%\FluentUSB\logs，按天分文件。
/// 常驻程序出问题时用户可把日志发回排查；任何写日志失败都不得影响主流程。
/// 自动清理超过保留天数的旧日志，避免长期常驻后无限累积。
/// </summary>
internal static class Log
{
    private const int RetentionDays = 14;

    private static readonly object Gate = new();

    private static readonly string LogDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "FluentUSB", "logs");

    private static int _lastCleanupDay;

    static Log()
    {
        // 启动时预创建目录，避免每次写日志都判断
        try { Directory.CreateDirectory(LogDirectory); }
        catch { /* 目录创建失败时 Write 内还会再试一次 */ }

        ScheduleCleanup(DateTime.Now);
    }

    /// <summary>日志目录（设置页「关于」中展示）。</summary>
    public static string DirectoryPath => LogDirectory;

    public static void Info(string message) => Write("INFO", message);

    public static void Warn(string message) => Write("WARN", message);

    public static void Error(string message, Exception? exception = null) =>
        Write("ERROR", exception is null ? message : $"{message}{Environment.NewLine}{exception}");

    /// <summary>删除超过保留天数的日志文件；失败时静默忽略，不影响主流程。</summary>
    public static void CleanupOldLogs()
    {
        try
        {
            if (!Directory.Exists(LogDirectory))
                return;

            var cutoff = DateTime.Now.AddDays(-RetentionDays);
            foreach (var file in Directory.EnumerateFiles(LogDirectory, "fluentusb-*.log"))
            {
                try
                {
                    var name = Path.GetFileNameWithoutExtension(file);
                    var stamp = name.Length > "fluentusb-".Length
                        ? name["fluentusb-".Length..]
                        : string.Empty;
                    var fileDate = DateTime.TryParseExact(
                        stamp,
                        "yyyyMMdd",
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.None,
                        out var parsed)
                        ? parsed
                        : File.GetLastWriteTime(file);

                    if (fileDate < cutoff)
                        File.Delete(file);
                }
                catch
                {
                    // 单个日志删除失败不影响其它日志
                }
            }
        }
        catch
        {
            // 清理失败时静默忽略
        }
    }

    private static void ScheduleCleanup(DateTime now)
    {
        var day = now.Year * 10000 + now.Month * 100 + now.Day;
        if (_lastCleanupDay == day)
            return;

        _lastCleanupDay = day;
        _ = Task.Run(CleanupOldLogs);
    }

    private static void Write(string level, string message)
    {
        try
        {
            var now = DateTime.Now;
            var line = $"{now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}{Environment.NewLine}";
            var file = Path.Combine(LogDirectory, $"fluentusb-{now:yyyyMMdd}.log");

            lock (Gate)
            {
                Directory.CreateDirectory(LogDirectory);
                File.AppendAllText(file, line);
            }

            // 常驻多天时跨天也触发一次清理（内部有按天去重）
            ScheduleCleanup(now);
        }
        catch
        {
            // 日志本身失败时静默忽略，避免掩盖真正的问题
        }
    }
}
