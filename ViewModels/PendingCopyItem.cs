using FluentUSB.Models;

namespace FluentUSB.ViewModels;

/// <summary>文件浏览器「待复制列表」中的条目：跨文件夹收集，随窗口会话保存。</summary>
public sealed class PendingCopyItem
{
    public PendingCopyItem(string path, string name, string directoryName, bool isDirectory)
    {
        Path = path;
        Name = name;
        DirectoryName = directoryName;
        IsDirectory = isDirectory;
    }

    public string Path { get; }

    public string Name { get; }

    /// <summary>来源文件夹路径，列表中作副标题显示。</summary>
    public string DirectoryName { get; }

    public bool IsDirectory { get; }

    public string IconGlyph => FileEntry.GlyphOf(Name, IsDirectory);
}
