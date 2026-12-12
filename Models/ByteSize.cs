namespace FluentUSB.Models;

/// <summary>字节容量的统一格式化，避免各处各写一份换算逻辑。</summary>
internal static class ByteSize
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB"];

    /// <summary>如 15902400000 → "14.8 GB"。</summary>
    public static string Format(long bytes)
    {
        double size = bytes;
        var unit = 0;

        while (size >= 1024 && unit < Units.Length - 1)
        {
            size /= 1024;
            unit++;
        }

        return $"{size:0.#} {Units[unit]}";
    }
}
