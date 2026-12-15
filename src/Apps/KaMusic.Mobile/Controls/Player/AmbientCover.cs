using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using KugouAvaloniaPlayer.Services;

namespace KaMusic.Mobile.Controls.Player;

// Reuse the loaded artwork. Only a small, independently owned copy leaves the UI thread.
public sealed class AmbientCover : Image
{
    public static readonly StyledProperty<IImage?> ArtworkProperty =
        AvaloniaProperty.Register<AmbientCover, IImage?>(nameof(Artwork));

    private int _generation;
    private Bitmap? _blurred;

    public AmbientCover()
    {
        Stretch = Stretch.UniformToFill;
        IsHitTestVisible = false;
    }

    public IImage? Artwork
    {
        get => GetValue(ArtworkProperty);
        set => SetValue(ArtworkProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ArtworkProperty || change.Property == IsVisibleProperty)
            Refresh();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Refresh();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Clear();
    }

    private void Clear()
    {
        _generation++;
        Source = null;
        _blurred?.Dispose();
        _blurred = null;
    }

    private async void Refresh()
    {
        Clear();
        if (!this.IsAttachedToVisualTree() || !IsVisible || Artwork is not Bitmap cover)
            return;

        var generation = _generation;
        try
        {
            var pixels = cover.PixelSize;
            var scale = Math.Min(1, 128d / Math.Max(pixels.Width, pixels.Height));
            var size = new PixelSize(Math.Max(1, (int)(pixels.Width * scale)), Math.Max(1, (int)(pixels.Height * scale)));
            using var preview = cover.CreateScaledBitmap(size, BitmapInterpolationMode.LowQuality);
            var png = await Task.Run(() =>
            {
                using var data = new MemoryStream();
                preview.Save(data, PngBitmapEncoderOptions.Default);
                return StaticImageBlurProcessor.CreateBlurredPng(data.ToArray(), 52, 393);
            });
            if (generation != _generation)
                return;

            using var stream = new MemoryStream(png, writable: false);
            Source = _blurred = new Bitmap(stream);
        }
        catch (Exception error)
        {
            // A failed or evicted cover leaves the gradient in place.
            Serilog.Log.Debug(error, "无法生成封面背景");
        }
    }
}
