namespace KugouAvaloniaPlayer.ViewModels;

/// <summary>Hosts that defer initial loads start them when the corresponding page becomes active.</summary>
public sealed class PageLoadOptions
{
    public bool DeferInitialLoad { get; init; }
}
