using Avalonia;
using Avalonia.Controls;

namespace KaMusic.Mobile.Controls.Core;

/// <summary>
/// A <see cref="Border"/> whose height matches its available width in a single layout pass,
/// avoiding the double-measure cycle caused by <c>Height="{Binding $self.Bounds.Width}"</c>.
/// </summary>
public sealed class SquareBorder : Border
{
    protected override Size MeasureOverride(Size availableSize)
    {
        if (double.IsFinite(availableSize.Width) && availableSize.Width > 0)
        {
            var side = availableSize.Width;
            base.MeasureOverride(new Size(side, side));
            return new Size(side, side);
        }

        return base.MeasureOverride(availableSize);
    }
}
