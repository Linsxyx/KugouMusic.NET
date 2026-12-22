using System.Security.Cryptography;
using System.Text;
using Avalonia.Threading;
using Foundation;
using KugouAvaloniaPlayer.Services;
using Serilog;
using UIKit;
using UniformTypeIdentifiers;
using KaMusic.Core.Library;

namespace KaMusic.iOS.Services;

internal sealed class IosFolderPickerService : IFolderPickerService
{
    public async Task<string?> PickSingleFolderAsync(string title) =>
        (await PickAsync(title, UTTypes.Folder, false)).FirstOrDefault();

    public async Task<string?> PickSingleImageFileAsync(string title) =>
        (await PickAsync(title, UTTypes.Image, false)).FirstOrDefault();

    public Task<IReadOnlyList<string>> PickAudioFilesAsync(string title) => PickAsync(title, UTTypes.Audio, true);

    private static async Task<IReadOnlyList<string>> PickAsync(string title, UTType type, bool multiple)
    {
        var urls = await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var host = IosPlatformServices.Window?.RootViewController;
            if (host == null || host.PresentedViewController != null) return Array.Empty<NSUrl>();
            var result = new TaskCompletionSource<NSUrl[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var picker = new UIDocumentPickerViewController([type], false)
            {
                Title = title,
                AllowsMultipleSelection = multiple,
                ModalPresentationStyle = UIModalPresentationStyle.FullScreen
            };
            picker.DidPickDocumentAtUrls += (_, args) => result.TrySetResult(args.Urls);
            picker.WasCancelled += (_, _) => result.TrySetResult([]);
            host.PresentViewController(picker, true, null);
            return await result.Task;
        });

        return await Task.Run(() =>
        {
            List<string> paths = [];
            foreach (var url in urls)
            {
                var scoped = url.StartAccessingSecurityScopedResource();
                try
                {
                    Import(url, type, paths);
                }
                catch (Exception error)
                {
                    Log.Warning(error, "Cannot import selected document");
                }
                finally
                {
                    if (scoped) url.StopAccessingSecurityScopedResource();
                }
            }
            return paths;
        });
    }

    private static void Import(NSUrl url, UTType type, List<string> paths)
    {
        if (url.Path is not { } source) return;
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)));
        var root = Path.Combine(AppStoragePaths.DataDirectory, type == UTTypes.Image ? "covers" : "imports", id);
        var target = Path.Combine(root, Path.GetFileName(source));
        if (type == UTTypes.Folder)
        {
            Directory.CreateDirectory(target);
            foreach (var file in new IosLocalMusicScanner().EnumerateFiles(source, CancellationToken.None))
            {
                using var child = NSUrl.FromFilename(file);
                CopyDocument(child, Path.Combine(target, Path.GetRelativePath(source, file)), false);
            }
        }
        else
        {
            if (type == UTTypes.Audio && !LocalMusicLibraryService.IsSupportedAudioFile(source, null)) return;
            CopyDocument(url, target, type == UTTypes.Image);
        }
        paths.Add(target);
    }

    // Coordinated reads also materialize placeholders in iCloud Drive and file providers.
    private static void CopyDocument(NSUrl url, string target, bool image)
    {
        var directory = Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temp = Path.Combine(directory.FullName, Path.GetRandomFileName());
        using var coordinator = new NSFileCoordinator();
        try
        {
            Exception? failure = null;
            coordinator.CoordinateRead(url, NSFileCoordinatorReadingOptions.WithoutChanges, out var error, local =>
            {
                try
                {
                    if (image && new FileInfo(local.Path!).Length > 8 * 1024 * 1024)
                        throw new IOException("封面图片不能超过 8 MB。");
                    File.Copy(local.Path!, temp);
                }
                catch (Exception ex) { failure = ex; } // Don't unwind through the native callback.
            });
            if (error != null || failure != null) throw new IOException(error?.LocalizedDescription ?? "导入失败", failure);
            File.Move(temp, target, true);
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
