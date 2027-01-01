using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia.Controls.Notifications;
using KugouAvaloniaPlayer.Models;
using KaMusic.Core.Library;
using KugouAvaloniaPlayer.ViewModels;

namespace KugouAvaloniaPlayer.Services;

public static class KugouDialogManagerConfirmationExtensions
{
    public static Task<bool> ConfirmDestructiveAsync(
        this IKugouDialogManager? dialogManager,
        string title,
        string message,
        string confirmText,
        string cancelText = "取消")
    {
        if (dialogManager is null)
            return Task.FromResult(false);

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var shown = dialogManager.CreateDialog()
            .OfType(NotificationType.Error)
            .WithTitle(title)
            .WithContent(message)
            .WithActionButton(cancelText, _ => tcs.TrySetResult(false), true, "ghost", "EscapeDialogCancelButton")
            .WithActionButton(confirmText, _ => tcs.TrySetResult(true), true, "danger")
            .OnDismissed(_ => tcs.TrySetResult(false))
            .TryShow();

        if (!shown)
            tcs.TrySetResult(false);

        return tcs.Task;
    }
}

public interface IFolderPickerService
{
    Task<string?> PickSingleFolderAsync(string title);
    Task<string?> PickSingleImageFileAsync(string title);
    Task<IReadOnlyList<string>> PickAudioFilesAsync(string title);
}

public interface ICreatePlaylistDialogService
{
    Task<string?> PromptPlaylistNameAsync(string? defaultValue = null);

    Task<string?> PromptTextAsync(string title, string watermark, string? defaultValue = null,
        string confirmText = "确定");

    Task<LocalPlaylistEditResult?> PromptLocalPlaylistEditAsync(string currentName, string? currentCoverPath);

    Task<JellyfinConnectionOptions?> PromptJellyfinConnectionAsync(JellyfinServerSettings? currentSettings);

    Task<JellyfinLibrary?> PromptJellyfinLibraryAsync(IReadOnlyList<JellyfinLibrary> libraries);

    Task<PlaylistItem?> PromptSelectLocalPlaylistAsync(
        IReadOnlyList<PlaylistItem> manualPlaylists,
        Func<string, Task<PlaylistItem?>>? createPlaylistAsync = null);
}

public sealed record LocalPlaylistEditResult(string Name, string? CoverPath);

public interface ILocalMusicSearchDialogService
{
    void Show(Func<LocalTrackSearchResult, Task> openResultAction);
}

public interface ITrackPlaylistSearchDialogService
{
    void Show(SongItem song, Func<LocalTrackSearchResult, Task> openResultAction);
}

public interface IAppUpdateService
{
    Task<UpdateCheckResult> CheckForUpdatesAsync(bool showNoUpdateToast = false);
}

public interface ILoginDialogService
{
    void ShowLoginDialog(LoginViewModel loginViewModel);
    void ShowSessionExpiredDialog();
}

public interface IMainWindowService
{
    void ShowMainWindow();
    void Minimize();
    void ToggleFullScreen();
    void ToggleMaximize();
    void Close();
}
