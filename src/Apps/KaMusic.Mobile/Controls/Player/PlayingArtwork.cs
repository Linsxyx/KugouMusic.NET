using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Vela.Avalonia.Motion;

namespace KaMusic.Mobile.Controls.Player;

public sealed class PlayingArtwork : Border
{
    public static readonly StyledProperty<bool> IsPlayingProperty =
        AvaloniaProperty.Register<PlayingArtwork, bool>(nameof(IsPlaying));

    private const double PausedScale = 0.92;
    private readonly ScaleTransform _scale = new(PausedScale, PausedScale);
    private readonly SpringChannel _spring = new(PausedScale, VelaMotionTokens.Springs.Gentle);
    private readonly SpringRunner _runner;

    public PlayingArtwork()
    {
        RenderTransform = _scale;
        RenderTransformOrigin = RelativePoint.Center;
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
        if (VelaMotionOptions.ReducedMotion || !IsEffectivelyVisible)
        {
            _spring.Jump(target);
            _scale.ScaleX = _scale.ScaleY = target;
            return;
        }

        _spring.SetTarget(target);
        _runner.Wake();
    }

    private bool OnTick(double elapsed)
    {
        var active = _spring.Step(elapsed);
        _scale.ScaleX = _scale.ScaleY = _spring.Value;
        return active;
    }
}
