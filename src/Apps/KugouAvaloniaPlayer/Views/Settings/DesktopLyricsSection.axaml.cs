using Avalonia.Controls;
using Avalonia.Media;

namespace KugouAvaloniaPlayer.Views.Settings;

public partial class DesktopLyricsSection : UserControl
{
    private static readonly Color[] DefaultSwatches =
    [
        Colors.White,
        Color.Parse("#FFFFE082"),
        Color.Parse("#FF80DEEA"),
        Color.Parse("#FF90CAF9"),
        Color.Parse("#FFA5D6A7"),
        Color.Parse("#FFB39DDB"),
        Color.Parse("#FFF48FB1")
    ];

    public DesktopLyricsSection()
    {
        InitializeComponent();
        LyricColorPicker.Swatches.Clear();
        foreach (var color in DefaultSwatches)
            LyricColorPicker.Swatches.Add(color);
    }
}
