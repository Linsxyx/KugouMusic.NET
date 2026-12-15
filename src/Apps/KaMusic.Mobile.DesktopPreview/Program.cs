using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using KaMusic.Mobile.Services;
using KaMusic.Mobile.Views;
using KugouAvaloniaPlayer.Services;
using SimpleAudio;

namespace KaMusic.Mobile.DesktopPreview;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        MobileApp.ConfigurePlatform(new PreviewPlatform());
        return AppBuilder.Configure<PreviewApp>().UsePlatformDetect().WithInterFont()
            .LogToTrace().StartWithClassicDesktopLifetime(args);
    }
}

public sealed class PreviewApp : MobileApp
{
    protected override Window CreateDesktopWindow(MobileMainView view) => new PreviewWindow(view);
}

internal sealed class PreviewPlatform : DefaultMobilePlatformServices
{
    public override string DataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KaMusic.Mobile.DesktopPreview");
    public override bool IsAudioEnabled => true;
    public override void InitializeAudioEngine() => SimpleAudioPlayer.Initialize(SettingsManager.Settings.AudioOutputDeviceId);
    public override IFolderPickerService CreateFolderPickerService() => new PreviewFilePicker();
}

internal sealed class PreviewFilePicker : IFolderPickerService
{
    private static IStorageProvider? Storage =>
        (Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)
        ?.MainWindow?.StorageProvider;

    public async Task<string?> PickSingleFolderAsync(string title)
    {
        if (Storage is not { } storage)
            return null;
        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title });
        return folders.FirstOrDefault()?.TryGetLocalPath();
    }

    public async Task<string?> PickSingleImageFileAsync(string title)
    {
        if (Storage is not { } storage)
            return null;
        var images = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            FileTypeFilter = [FilePickerFileTypes.ImageAll]
        });
        return images.FirstOrDefault()?.TryGetLocalPath();
    }

    public async Task<IReadOnlyList<string>> PickAudioFilesAsync(string title)
    {
        if (Storage is not { } storage)
            return [];
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = true,
            FileTypeFilter = [new FilePickerFileType("音频") { Patterns = ["*.mp3", "*.flac", "*.ogg", "*.wav", "*.m4a", "*.aac", "*.ape", "*.webm"] }]
        });
        return files.Select(item => item.TryGetLocalPath()).OfType<string>().ToList();
    }
}
