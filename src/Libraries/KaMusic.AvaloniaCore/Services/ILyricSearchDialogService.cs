using System.Threading.Tasks;
using KaMusic.Core.Lyrics;
using KugouAvaloniaPlayer.ViewModels;

namespace KugouAvaloniaPlayer.Services;

public enum LyricSearchSelectionAction
{
    Apply,
    ResetToDefault
}

public sealed record LyricSearchSelectionResult(
    LyricSearchSelectionAction Action,
    OnlineLyricCandidate? Candidate = null);

public interface ILyricSearchDialogService
{
    Task<LyricSearchSelectionResult?> SearchAndSelectAsync(
        SongItem song,
        OnlineLyricCandidate? currentSelection);
}
