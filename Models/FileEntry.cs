using System;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;

namespace FluentUSB.Models;

/// <summary>文件浏览器的排序列。</summary>
public enum FileSortColumn
{
    Name,
    Modified,
    Type,
    Size,
}

/// <summary>文件浏览器的分组依据。</summary>
public enum FileGroupBy
{
    None,
    Name,
    Modified,
    Type,
    Size,
}

/// <summary>
/// 文件浏览器列表中的一行：文件/文件夹（<see cref="FileEntry"/>）或分组标题（FileGroupRow）。
/// 封闭层次结构：只在本程序集内派生，编译器能对所有行类型做穷尽检查。
/// </summary>
public closed class FileListItem : ObservableObject;

/// <summary>
/// 文件浏览器中的一行（文件夹或文件）。
/// 字段与真实文件系统的 DirectoryInfo / FileInfo 对齐；示例盘的路径为虚拟的 DEMO:\ 路径。
/// </summary>
public sealed partial class FileEntry : FileListItem
{
    public FileEntry(string path, string name, bool isDirectory, DateTime modified, long size, bool isHidden = false)
    {
        Path = path;
        Name = name;
        IsDirectory = isDirectory;
        Modified = modified;
        Size = size;
        IsHidden = isHidden;

        // 展示文本只依赖构造参数，提前算好：列表绑定时不必反复格式化与查扩展名
        ModifiedText = modified.ToString("yyyy/MM/dd HH:mm");
        SizeText = isDirectory ? string.Empty : ByteSize.Format(size);
        TypeText = isDirectory ? "文件夹" : DescribeType(name);
        IconGlyph = GlyphOf(name, isDirectory);
    }

    /// <summary>完整路径，用于打开、复制、删除等操作。</summary>
    public string Path { get; }

    public string Name { get; }

    public bool IsDirectory { get; }

    /// <summary>是否带隐藏或系统属性；显示隐藏文件时列表会将其略微变淡。</summary>
    public bool IsHidden { get; }

    public DateTime Modified { get; }

    public long Size { get; }

    public string ModifiedText { get; }

    public string SizeText { get; }

    public string TypeText { get; }

    /// <summary>Segoe Fluent Icons 图标码位，按文件类别区分。</summary>
    public string IconGlyph { get; }

    /// <summary>Shell 提取到的缩略图；为空时列表回退显示 <see cref="IconGlyph"/>。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasThumbnail))]
    private Bitmap? _thumbnail;

    public bool HasThumbnail => Thumbnail is not null;

    /// <summary>是否已经请求过缩略图，避免虚拟化行复用或刷新时重复排队。</summary>
    internal bool ThumbnailRequested { get; set; }

    /// <summary>已尝试提取的次数（含自动重试），用于限制失败重试次数。</summary>
    internal int ThumbnailAttempts { get; set; }

    /// <summary>请求代次：取消或重新请求后递增，旧回调与旧重试定时器据此失效。</summary>
    internal int ThumbnailGeneration { get; set; }

    /// <summary>是否被选中（供复制/删除等命令使用）。</summary>
    [ObservableProperty]
    private bool _isSelected;

    internal static string GlyphOf(string name, bool isDirectory)
    {
        if (isDirectory)
            return "\uE8B7";

        return System.IO.Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".webp" or ".svg" => "\uEB9F",
            ".mp4" or ".mkv" or ".mov" or ".avi" => "\uE714",
            ".mp3" or ".flac" or ".wav" or ".m4a" => "\uE8D6",
            ".zip" or ".rar" or ".7z" => "\uE7B8",
            ".exe" or ".msi" => "\uE7EF",
            _ => "\uE8A5",
        };
    }

    private static string DescribeType(string name)
    {
        var extension = System.IO.Path.GetExtension(name).ToLowerInvariant();
        return extension switch
        {
            "" => "文件",
            ".txt" or ".md" => "文本文档",
            ".pdf" => "PDF 文档",
            ".doc" or ".docx" => "Word 文档",
            ".xls" or ".xlsx" or ".csv" => "Excel 工作表",
            ".ppt" or ".pptx" => "PowerPoint 演示文稿",
            ".zip" or ".rar" or ".7z" => "压缩文件",
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".webp" or ".svg" => "图片",
            ".mp4" or ".mkv" or ".mov" or ".avi" => "视频",
            ".mp3" or ".flac" or ".wav" or ".m4a" => "音频",
            ".exe" => "应用程序",
            ".msi" => "Windows 安装包",
            _ => $"{extension.TrimStart('.').ToUpperInvariant()} 文件",
        };
    }
}
