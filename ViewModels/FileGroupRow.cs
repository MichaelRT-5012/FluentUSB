using CommunityToolkit.Mvvm.ComponentModel;
using FluentUSB.Models;

namespace FluentUSB.ViewModels;

/// <summary>
/// 分组标题行：显示分组名与项目数。展开后的文件行直接排在它后面，
/// 与标题行共用同一个扁平列表，滚动时逐行虚拟化。
/// </summary>
public sealed partial class FileGroupRow : FileListItem
{
    public FileGroupRow(string key, string title, int count)
    {
        Key = key;
        Title = title;
        Count = count;
    }

    public string Key { get; }

    public string Title { get; }

    /// <summary>该分组的项目数（展开与否都显示同样的数量）。</summary>
    public int Count { get; }

    public string CountText => $"{Count} 项";

    [ObservableProperty]
    private bool _isExpanded = true;
}
