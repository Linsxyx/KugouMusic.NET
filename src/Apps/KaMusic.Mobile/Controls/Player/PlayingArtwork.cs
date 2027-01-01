using Avalonia;
using Avalonia.Controls;
using Vela.Avalonia.Motion;

namespace KaMusic.Mobile.Controls.Player;

public sealed class PlayingArtwork : Decorator
{
    public static readonly StyledProperty<bool> IsPlayingProperty =
        AvaloniaProperty.Register<PlayingArtwork, bool>(nameof(IsPlaying));

    private const double PausedScale = 0.92;
    private readonly SpringChannel _spring = new(PausedScale, VelaMotionTokens.Springs.Gentle);
    private readonly SpringRunner _runner;

    public PlayingArtwork()
    {
        _runner = new SpringRunner(this, OnTick);
        DetachedFromVisualTree += (_, _) => _runner.Stop();
    }

    public bool IsPlaying
    {
        get => GetValue(IsPlayingProperty);
        set => SetValue(IsPlayingProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != IsPlayingProperty)
            return;

        var target = IsPlaying ? 1 : PausedScale;
        if (VelaMotion.IsReducedMotionEffective(this) || !IsEffectivelyVisible)
        {
            _spring.Jump(target);
            InvalidateArrange();
            return;
        }

        _spring.SetTarget(target);
        _runner.Wake();
    }

    // The sheet interpolates the anchor's layout bounds. A Viewbox or a
    // render transform would leave it measuring the unscaled cover.
    protected override Size ArrangeOverride(Size finalSize)
    {
        var side = Math.Min(400, Math.Min(finalSize.Width, finalSize.Height)) * _spring.Value;
        Child?.Arrange(new Rect((finalSize.Width - side) / 2, (finalSize.Height - side) / 2, side, side));
        return finalSize;
    }

    private bool OnTick(double elapsed)
    {
        var active = _spring.Step(elapsed);
        InvalidateArrange();
        return active;
    }
}
