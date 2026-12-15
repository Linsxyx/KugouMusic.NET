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
        intent.SetType(mime);
        intent.PutExtra(Intent.ExtraAllowMultiple, multiple);
        using var result = await platform.PickAsync(intent);
        if (result == null)
            return [];

        return await Task.Run<IReadOnlyList<string>>(() =>
        {
            List<string> paths = [];
            var clip = result.ClipData;
            for (var i = 0; i < (clip?.ItemCount ?? 1); i++)
            {
                using var uri = clip == null ? result.Data : clip.GetItemAt(i)?.Uri;
                if (uri == null)
                    continue;
                try
                {
                    using var cursor = Resolver.Query(uri, ["_display_name"], null, null, null);
                    if (cursor?.MoveToFirst() == true && cursor.GetString(0) is { } name)
                        paths.Add(Import(uri, name, 0, CancellationToken.None));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Java.Lang.Exception)
                {
                    Log.Warning(ex, "Cannot import selected document");
                }
            }
            return paths;
        });
    }

    // AppCore reads tags, seeks and plays using ordinary paths. SAF providers need
    // not have such a path. Keep a stable private copy and replace it atomically.
    internal static string Import(Uri uri, string name, long modifiedMs, CancellationToken token)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uri.ToString()!)));
        var directory = Path.Combine(AndroidPlatformServices.Instance.DataDirectory, "imports", key);
        name = Path.GetFileName(name);
        if (name is "" or "." or "..")
            throw new IOException("Invalid document name.");
        var path = Path.Combine(directory, name);
        if (modifiedMs > 0 && File.Exists(path) &&
            new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeMilliseconds() == modifiedMs)
            return path;

        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, Path.GetRandomFileName());
        try
        {
            using var source = Resolver.OpenInputStream(uri) ?? throw new IOException("Cannot open document.");
            using (var output = File.Create(temp))
            {
                var buffer = new byte[65536];
                int read;
                while ((read = source.Read(buffer)) > 0)
                {
                    token.ThrowIfCancellationRequested();
                    output.Write(buffer, 0, read);
                }
            }
            if (modifiedMs > 0)
                File.SetLastWriteTimeUtc(temp, DateTimeOffset.FromUnixTimeMilliseconds(modifiedMs).UtcDateTime);
            File.Move(temp, path, true);
            return path;
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
