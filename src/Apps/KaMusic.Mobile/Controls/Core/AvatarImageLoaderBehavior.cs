using System.Runtime.CompilerServices;
using AsyncImageLoader;
using Avalonia;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KugouAvaloniaPlayer.Services;
using Serilog;
using Vela.Avalonia.Controls;

namespace KaMusic.Mobile.Controls.Core;

/// <summary>
/// Attached behavior that loads remote avatar bitmaps directly via <see cref="ImageLoader.AsyncImageLoader"/>
/// onto <see cref="VelaAvatar.Source"/>, eliminating hidden <see cref="Avalonia.Controls.Image"/> proxy elements
/// in virtualized lists.
/// </summary>
public sealed class AvatarImageLoaderBehavior
{
    private sealed class AvatarLoadState
    {
        public int Version;
        public string? LoadedUrl;
        public bool LifecycleHooked;
    }

    private static readonly ConditionalWeakTable<VelaAvatar, AvatarLoadState> States = new();

    public static readonly AttachedProperty<string?> SourceUrlProperty =
        AvaloniaProperty.RegisterAttached<AvatarImageLoaderBehavior, VelaAvatar, string?>("SourceUrl");

    public static readonly AttachedProperty<int> DecodeWidthProperty =
        AvaloniaProperty.RegisterAttached<AvatarImageLoaderBehavior, VelaAvatar, int>("DecodeWidth", 96);

    static AvatarImageLoaderBehavior()
    {
        SourceUrlProperty.Changed.AddClassHandler<VelaAvatar>(static (avatar, _) => ScheduleLoad(avatar));
        DecodeWidthProperty.Changed.AddClassHandler<VelaAvatar>(static (avatar, _) => ScheduleLoad(avatar));
    }

    public static string? GetSourceUrl(VelaAvatar element) => element.GetValue(SourceUrlProperty);
    public static void SetSourceUrl(VelaAvatar element, string? value) => element.SetValue(SourceUrlProperty, value);

    public static int GetDecodeWidth(VelaAvatar element) => element.GetValue(DecodeWidthProperty);
    public static void SetDecodeWidth(VelaAvatar element, int value) => element.SetValue(DecodeWidthProperty, value);

    private static void ScheduleLoad(VelaAvatar avatar)
    {
        var state = States.GetOrCreateValue(avatar);
        if (!state.LifecycleHooked)
        {
            state.LifecycleHooked = true;
            avatar.AttachedToVisualTree += OnAttachedToVisualTree;
            avatar.DetachedFromVisualTree += OnDetachedFromVisualTree;
        }

        var rawUrl = GetSourceUrl(avatar);
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            Interlocked.Increment(ref state.Version);
            state.LoadedUrl = null;
            avatar.Source = null;
            return;
        }

        var decodeWidth = Math.Max(32, GetDecodeWidth(avatar));
        var normalizedUrl = BoundedDiskCachedWebImageLoader.ForThumbnailCover(rawUrl, decodeWidth) ?? rawUrl;
        if (string.Equals(state.LoadedUrl, normalizedUrl, StringComparison.Ordinal) && avatar.Source is not null)
            return;

        var version = Interlocked.Increment(ref state.Version);
        state.LoadedUrl = null;
        avatar.Source = null;

        _ = LoadAsync(avatar, state, normalizedUrl, version);
    }

    private static void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is VelaAvatar avatar && avatar.Source is null && !string.IsNullOrWhiteSpace(GetSourceUrl(avatar)))
            ScheduleLoad(avatar);
    }

    private static void OnDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is VelaAvatar avatar && States.TryGetValue(avatar, out var state))
            Interlocked.Increment(ref state.Version);
    }

    private static async Task LoadAsync(VelaAvatar avatar, AvatarLoadState state, string normalizedUrl, int version)
    {
        try
        {
            var bitmap = await ImageLoader.AsyncImageLoader.ProvideImageAsync(normalizedUrl).ConfigureAwait(false);
            if (Volatile.Read(ref state.Version) != version)
                return;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (Volatile.Read(ref state.Version) != version)
                    return;

                state.LoadedUrl = normalizedUrl;
                avatar.Source = bitmap;
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "加载评论头像失败: {Url}", normalizedUrl);
        }
    }
}
