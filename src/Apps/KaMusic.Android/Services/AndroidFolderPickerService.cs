using System.Security.Cryptography;
using System.Text;
using Android.App;
using Android.Content;
using KugouAvaloniaPlayer.Services;
using Serilog;
using Uri = Android.Net.Uri;

namespace KaMusic.Android.Services;

internal sealed class AndroidFolderPickerService(AndroidPlatformServices platform) : IFolderPickerService
{
    private static ContentResolver Resolver => Application.Context.ContentResolver!;

    public async Task<string?> PickSingleFolderAsync(string title)
    {
        switch (await platform.ChooseMusicSourceAsync(title))
        {
            case 0:
                return await platform.RequestPermissionAsync(AndroidPlatformServices.AudioPermission)
                    ? AndroidLocalMusicScanner.MediaRoot : null;
            case 1:
                using (var intent = new Intent(Intent.ActionOpenDocumentTree))
                {
                    intent.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantPersistableUriPermission);
                    using var result = await platform.PickAsync(intent);
                    if (result?.Data is not { } tree)
                        return null;
                    try
                    {
                        Resolver.TakePersistableUriPermission(tree, ActivityFlags.GrantReadUriPermission);
                        return tree.ToString();
                    }
                    catch (Java.Lang.SecurityException ex)
                    {
                        Log.Warning(ex, "Cannot retain access to the selected music folder");
                        return null;
                    }
                }
            default:
                return null;
        }
    }

    public async Task<string?> PickSingleImageFileAsync(string title) =>
        (await PickFilesAsync("image/*", false)).FirstOrDefault();

    public Task<IReadOnlyList<string>> PickAudioFilesAsync(string title) => PickFilesAsync("audio/*", true);

    private async Task<IReadOnlyList<string>> PickFilesAsync(string mime, bool multiple)
    {
        using var intent = new Intent(Intent.ActionOpenDocument);
        intent.AddCategory(Intent.CategoryOpenable);
        intent.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantPersistableUriPermission);
        intent.SetType(mime);
        intent.PutExtra(Intent.ExtraAllowMultiple, multiple);
        using var result = await platform.PickAsync(intent);
        if (result == null)
            return [];

        return await Task.Run<IReadOnlyList<string>>(() =>
        {
            List<string> paths = [];
            var roots = AndroidLocalMediaProvider.GetVolumeRoots();
            var clip = result.ClipData;
            for (var i = 0; i < (clip?.ItemCount ?? 1); i++)
            {
                using var uri = clip == null ? result.Data : clip.GetItemAt(i)?.Uri;
                if (uri == null)
                    continue;
                try
                {
                    if (mime == "image/*")
                    {
                        paths.Add(SaveCover(uri));
                        break;
                    }
                    try
                    {
                        Resolver.TakePersistableUriPermission(uri, ActivityFlags.GrantReadUriPermission);
                    }
                    catch (Java.Lang.SecurityException ex)
                    {
                        Log.Warning(ex, "Provider only granted temporary read access");
                    }
                    paths.Add(AndroidLocalMediaProvider.ResolveDocument(uri, roots));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Java.Lang.Exception)
                {
                    Log.Warning(ex, "Cannot import selected document");
                }
            }
            return paths;
        });
    }

    private static string SaveCover(Uri uri)
    {
        const int maxBytes = 8 * 1024 * 1024;
        if (Resolver.GetType(uri)?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) != true)
            throw new IOException("请选择图片文件。");
        var directory = Directory.CreateDirectory(Path.Combine(AppStoragePaths.DataDirectory, "covers"));
        var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uri.ToString()!)));
        var path = Path.Combine(directory.FullName, name);
        var temp = Path.Combine(directory.FullName, Path.GetRandomFileName());
        try
        {
            using var source = Resolver.OpenInputStream(uri) ?? throw new IOException("无法打开封面图片。");
            using (var output = File.Create(temp))
            {
                var buffer = new byte[65536];
                int read;
                while ((read = source.Read(buffer)) > 0)
                {
                    if (output.Length + read > maxBytes)
                        throw new IOException("封面图片不能超过 8 MB。");
                    output.Write(buffer, 0, read);
                }
            }
            File.Move(temp, path, true);
            return path;
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
