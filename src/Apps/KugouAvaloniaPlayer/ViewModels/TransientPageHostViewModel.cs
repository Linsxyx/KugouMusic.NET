using CommunityToolkit.Mvvm.ComponentModel;

namespace KugouAvaloniaPlayer.ViewModels;

/// <summary>
///     Single reusable navigation-deck slot for transient detail pages (e.g. singer, online collection,
///     discover tag). Isolating transient pages behind one stable key prevents <c>VelaPageDeck</c>
///     in <c>KeepAlive</c> mode from retaining disposed transient ViewModels and their visual trees.
/// </summary>
public sealed partial class TransientPageHostViewModel : PageViewModelBase
{
    public override string DisplayName => CurrentPage?.DisplayName ?? string.Empty;
    public override string Icon => CurrentPage?.Icon ?? string.Empty;

    [ObservableProperty]
    public partial PageViewModelBase? CurrentPage { get; set; }
}
