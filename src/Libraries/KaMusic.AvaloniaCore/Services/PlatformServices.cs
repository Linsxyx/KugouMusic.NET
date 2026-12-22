using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services.Jellyfin;
using KugouAvaloniaPlayer.ViewModels;

namespace KugouAvaloniaPlayer.Services;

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
