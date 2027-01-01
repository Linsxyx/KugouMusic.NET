using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KaMusic.Mobile.Controls.Player;
using KugouAvaloniaPlayer.Services;
using Vela.Avalonia.Motion;
using Xunit;

namespace KaMusic.Mobile.Tests;

public sealed class Vela038UpgradeTests
{
    [AvaloniaFact]
    public void ImeCompositionHelper_AndVela038TextBoxWatermark_RespondToPreeditText()
    {
        var textBox = new TextBox
        {
            PlaceholderText = "搜索歌曲、歌手或专辑",
        };
        var window = new Window { Width = 360, Height = 120, Content = textBox };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var presenter = textBox.GetVisualDescendants().OfType<TextPresenter>().First();
            var watermark = textBox.GetVisualDescendants().OfType<TextBlock>().First(t => t.Name == "PART_Watermark");

            Assert.False(ImeCompositionHelper.IsComposing(textBox));
            Assert.True(watermark.IsVisible);

            presenter.PreeditText = "zhoujielun";
            Dispatcher.UIThread.RunJobs();

            Assert.True(ImeCompositionHelper.IsComposing(textBox));
            Assert.False(watermark.IsVisible);

            var enterDuringPreedit = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Source = presenter,
                Key = Key.Enter,
            };
            Assert.True(ImeCompositionHelper.IsComposing(enterDuringPreedit, window));

            presenter.PreeditText = null;
            Dispatcher.UIThread.RunJobs();

            Assert.False(ImeCompositionHelper.IsComposing(textBox));
            Assert.True(watermark.IsVisible);
            Assert.False(ImeCompositionHelper.IsComposing(enterDuringPreedit, window));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void PlayingArtwork_RespectsSubtreeReducedMotion_WhenGlobalMotionEnabled()
    {
        var previous = VelaMotionOptions.ReducedMotion;
        VelaMotionOptions.ReducedMotion = false;
        try
        {
            var artwork = new PlayingArtwork
            {
                Width = 200,
                Height = 200,
                Child = new Border { Background = Avalonia.Media.Brushes.Gray },
            };
            var host = new Border { Child = artwork };
            VelaMotion.SetIsReducedMotion(host, true);

            var window = new Window { Width = 300, Height = 300, Content = host };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();

                artwork.IsPlaying = true;
                Dispatcher.UIThread.RunJobs();

                var springField = typeof(PlayingArtwork).GetField("_spring", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.NotNull(springField);
                var spring = Assert.IsType<SpringChannel>(springField!.GetValue(artwork));
                Assert.Equal(1.0, spring.Value, 3);
                Assert.False(spring.IsAnimating);
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            VelaMotionOptions.ReducedMotion = previous;
        }
    }
}
