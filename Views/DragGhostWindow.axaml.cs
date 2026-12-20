using Avalonia.Controls;

namespace FluentUSB.Views;

/// <summary>拖出文件时跟随指针的预览卡片。</summary>
public partial class DragGhostWindow : Window
{
    public DragGhostWindow()
    {
        InitializeComponent();
    }

    /// <summary>填充被拖动条目的图标、名称与数量。</summary>
    public void Configure(string name, string glyph, bool isDirectory, int count)
    {
        GlyphText.Text = glyph;
        GlyphText.Classes.Set("folder", isDirectory);
        NameText.Text = name;

        if (count > 1)
        {
            CountText.Text = $"共 {count} 项";
            CountText.IsVisible = true;
        }
    }
}
