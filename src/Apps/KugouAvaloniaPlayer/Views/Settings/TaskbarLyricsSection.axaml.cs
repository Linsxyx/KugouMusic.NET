using Avalonia.Controls;
using Avalonia.Media;
using Vela.Avalonia.Controls;

namespace KugouAvaloniaPlayer.Views.Settings;

public partial class TaskbarLyricsSection : UserControl
{
    private static readonly Color[] DefaultSwatches =
    [
        Color.Parse("#FF2E2E2E"),
        Color.Parse("#FF268EEB"),
        Colors.White,
        Color.Parse("#FFE5E7EB"),
        Color.Parse("#FF10B981"),
        Color.Parse("#FFF59E0B"),
        Color.Parse("#FFEC4899")
    ];

    public TaskbarLyricsSection()
    {
        InitializeComponent();
        SeedSwatches(UnplayedColorPicker);
        SeedSwatches(PlayedColorPicker);
    }

    private static void SeedSwatches(VelaColorPicker picker)
    {
        picker.Swatches.Clear();
        foreach (var color in DefaultSwatches)
            picker.Swatches.Add(color);
    }
}
