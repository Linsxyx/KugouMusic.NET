using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using KaMusic.Mobile.Services;
using KugouAvaloniaPlayer.Services;

namespace KaMusic.Mobile.Controls.Player;

public sealed class AmbientCover : Image
{
    public static readonly StyledProperty<IImage?> ArtworkProperty =
        AvaloniaProperty.Register<AmbientCover, IImage?>(nameof(Artwork));

    private int _generation;
    private Bitmap? _renderedArtwork;
    private Bitmap? _blurred;
    private bool _refreshDeferred;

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
        if (change.Property == ArtworkProperty && this.IsAttachedToVisualTree())
            Refresh();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        MobileBackgroundLifecycle.SuspendedChanged += OnBackgroundSuspendedChanged;
        Refresh();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        MobileBackgroundLifecycle.SuspendedChanged -= OnBackgroundSuspendedChanged;
        _refreshDeferred = false;
        ++_generation;
        Replace(null, null);
        base.OnDetachedFromVisualTree(e);
    }

    private void OnBackgroundSuspendedChanged(bool suspended)
    {
        if (suspended || !this.IsAttachedToVisualTree())
            return;
        if (_refreshDeferred || !ReferenceEquals(Artwork as Bitmap, _renderedArtwork))
            Refresh();
    }

    private void Replace(Bitmap? artwork, Bitmap? blurred)
    {
        var previous = _blurred;
        _renderedArtwork = artwork;
        Source = _blurred = blurred;
        previous?.Dispose();
    }

    // The expanded presenter stays mounted. Prewarm on artwork changes only, including
    // while collapsed. A pending replacement must not clear the previous backdrop.
    private async void Refresh()
    {
        var generation = ++_generation;
        if (Artwork is not Bitmap cover)
        {
            _refreshDeferred = false;
            Replace(null, null);
            return;
        }
        if (ReferenceEquals(cover, _renderedArtwork))
        {
            _refreshDeferred = false;
            return;
        }
        if (MobileBackgroundLifecycle.IsBackgroundSuspended)
        {
            _refreshDeferred = true;
            return;
        }
        _refreshDeferred = false;

        try
        {
            var blurred = await Task.Run(() => CreateBackdrop(cover));
            if (generation != _generation)
                blurred.Dispose();
            else
                Replace(cover, blurred);
        }
        catch (Exception error)
        {
            if (generation == _generation)
                Replace(null, null);
            Serilog.Log.Debug(error, "无法生成封面背景");
        }
    }

    private static Bitmap CreateBackdrop(Bitmap cover)
    {
        var pixels = cover.PixelSize;
        var scale = Math.Min(1, 128d / Math.Max(pixels.Width, pixels.Height));
        var size = new PixelSize(Math.Max(1, (int)(pixels.Width * scale)), Math.Max(1, (int)(pixels.Height * scale)));
        using var preview = cover.CreateScaledBitmap(size, BitmapInterpolationMode.LowQuality);
        using var data = new MemoryStream();
        preview.Save(data, PngBitmapEncoderOptions.Default);
        var png = StaticImageBlurProcessor.CreateBlurredPng(data.ToArray(), 52, 393);
        using var stream = new MemoryStream(png, writable: false);
        return new Bitmap(stream);
    }
}
