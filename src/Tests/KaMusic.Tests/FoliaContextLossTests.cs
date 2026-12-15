using Avalonia;
using AvaloniaLyrics;
using AvaloniaSilkEffects.Engine;
using AvaloniaSilkEffects.Tempera;
using KugouAvaloniaPlayer.Controls;
using Silk.NET.OpenGL;

namespace AvaloniaSilkEffects.Tests;

public sealed class FoliaContextLossTests
{
    [MacOpenGlFact]
    public void SameSizeReplacementContextRebuildsTheForegroundAndInlineBackdrop()
    {
        var size = new PixelSize(640, 360);
        var program = TemperaProgramCompiler.Compile(TemperaTests.SampleLines(), "recreate");
        var tempera = new TemperaEffectScene(new TemperaSongContext("recreate", program,
            TemperaTheme.MidnightDefault, new TemperaSongMetadata("星河", "海岸", "夜航")));
        var sonnet = SonnetSceneCaptureTests.CreatePlayerScene();
        sonnet.Tuning.TextureResolution = 1f;
        var article = FumeArticleLayoutEngine.Build(
            [new LyricLine { Text = "星河落在远方", Duration = TimeSpan.FromSeconds(8) }],
            size.Width, size.Height, "PingFang SC", 1, 1)!;
        var fume = new FumeEffectScene();
        fume.Publish(new Rect(0, 0, size.Width, size.Height), new FumeFrame(
            article, FumeBackgroundScene.Build(article, size.Width, size.Height), 4, 0, 4,
            article.Width / 2, article.Height / 2, 0.5, default, 1, 1, 1, "PingFang SC", true));

        IEffectScene[] scenes = [tempera, LumiereOpenGlTests.CreateScene(), sonnet, fume];
        foreach (var scene in scenes)
        {
            var backdrop = new LatentBackdropPass();
            Render(abandon: true);
            Render(abandon: false);

            void Render(bool abandon) => TemperaOpenGlTests.WithGl(gl =>
            {
                using var device = new EffectDevice(gl);
                using var target = new EffectFramebuffer(gl);
                target.EnsureSize(size.Width, size.Height);
                scene.Initialize(device);
                backdrop.Initialize(device);
                backdrop.Resize(size, 1);
                scene.Resize(size, 1);
                device.Render(scene, new EffectFrame(TimeSpan.FromSeconds(4), TimeSpan.Zero, size, 1, 0),
                    (int)target.Framebuffer, EffectColor.Transparent, backdrop: backdrop);
                Assert.True(device.FrameMetrics.DrawCalls > 3);
                if (abandon)
                    device.Abandon(); // No deinit callback before the old CGL context disappears.
                else
                {
                    scene.DisposeGpuResources();
                    backdrop.DisposeGpuResources();
                }
                Assert.Equal(GLEnum.NoError, gl.GetError());
            });
        }
    }
}
