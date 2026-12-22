using System;
using CommunityToolkit.Mvvm.ComponentModel;

namespace FluentUSB.ViewModels;

/// <summary>重名项目的处理方式。</summary>
public enum FileConflictChoice
{
    /// <summary>保留两份：新项目自动改名（如 name (2)）。</summary>
    KeepBoth,

    /// <summary>用新项目覆盖目标位置已有的项目。</summary>
    Replace,

    /// <summary>跳过新项目，目标位置保持原样。</summary>
    Skip,
}

/// <summary>重名冲突对话框中的一行：一个与目标位置重名的文件或文件夹。</summary>
public sealed partial class FileConflictItem : ObservableObject
{
    public FileConflictItem(string sourcePath, string destinationPath, string displayPath, bool isDirectory)
    {
        SourcePath = sourcePath;
        DestinationPath = destinationPath;
        DisplayPath = displayPath;
        IsDirectory = isDirectory;
    }

    /// <summary>拖入 / 粘贴来源路径。</summary>
    public string SourcePath { get; }

    /// <summary>目标位置中已存在的同名路径（也作为冲突项的唯一标识）。</summary>
    public string DestinationPath { get; }

    /// <summary>相对目标目录的展示路径，嵌套冲突时带上父级文件夹名。</summary>
    public string DisplayPath { get; }

    public bool IsDirectory { get; }

    public string IconGlyph => IsDirectory ? "\uE8B7" : "\uE8A5";

    /// <summary>用户修改了该项的处理方式（用于“对剩余项都这样”联动）。</summary>
    public event Action<FileConflictItem>? ChoiceChanged;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsReplace))]
    [NotifyPropertyChangedFor(nameof(IsSkip))]
    [NotifyPropertyChangedFor(nameof(IsKeepBoth))]
    private FileConflictChoice _choice = FileConflictChoice.KeepBoth;

    public bool IsReplace
    {
        get => Choice == FileConflictChoice.Replace;
        set
        {
            if (value && Choice != FileConflictChoice.Replace)
                Choice = FileConflictChoice.Replace;
        }
    }

    public bool IsSkip
    {
        get => Choice == FileConflictChoice.Skip;
        set
        {
            if (value && Choice != FileConflictChoice.Skip)
                Choice = FileConflictChoice.Skip;
        }
    }

    public bool IsKeepBoth
    {
        get => Choice == FileConflictChoice.KeepBoth;
        set
        {
            if (value && Choice != FileConflictChoice.KeepBoth)
                Choice = FileConflictChoice.KeepBoth;
        }
    }

    partial void OnChoiceChanged(FileConflictChoice value) => ChoiceChanged?.Invoke(this);
}
