using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using KaMusic.Mobile.Controls.Core;
using KaMusic.Mobile.Controls.Player;
using KaMusic.Mobile.ViewModels;
using KugouAvaloniaPlayer.ViewModels;
using Vela.Avalonia.Controls;

namespace KaMusic.Mobile.Views.Core;

public partial class MobileSingerView : UserControl
{
    private readonly ImmersiveDetailScrollController _scrollChrome;
    private MobileShellViewModel? Shell => this.FindAncestorOfType<MobileMainView>()?.Shell;

    public MobileSingerView()
    {
        InitializeComponent();
        _scrollChrome = new ImmersiveDetailScrollController(
            this,
            Tracks,
            TopChrome,
            HeaderBlur,
            HeroContent,
            SheetHeader,
            fallbackHeroHeight: 210,
            navigation: () => Shell?.Navigation,
            collapsedTitle: CollapsedTitle,
            isSearchOpen: () => SongQuery.IsVisible);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _scrollChrome.Attach();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _scrollChrome.Detach();
        base.OnDetachedFromVisualTree(e);
    }

    private void GoBack(object? sender, RoutedEventArgs e) => Shell?.Navigation.PopPage();

    private void ToggleSearch(object? sender, RoutedEventArgs e)
    {
        SongQuery.IsVisible = !SongQuery.IsVisible;
        if (SongQuery.IsVisible)
            SongQuery.Focus();
        else if (!string.IsNullOrEmpty(SongQuery.Text))
            SongQuery.Text = "";
        _scrollChrome.Update();
    }

    private void OnQueryChanged(object? sender, TextChangedEventArgs e)
    {
        Tracks.ScrollToTop();
        var searching = !string.IsNullOrWhiteSpace(SongQuery.Text);
        Tracks.EmptyTitle = searching ? "暂无匹配的歌曲" : "暂无歌曲";
        EmptyAlbums.Title = searching ? "暂无匹配的专辑" : "暂无专辑";
    }

    private void ShowMore(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SingerViewModel singer)
            return;
        var actions = singer.SortOptions.Select(option => new VelaActionSheetItem
        {
            Title = option, Icon = singer.CurrentSortText == option ? PlayerIcons.Check : null,
            OnClick = () =>
            {
                Tracks.ScrollToTop();
                singer.CurrentSortText = option;
            }
        }).ToList();
        if (Tracks.Songs?.Count > 0)
            actions.Add(new() { Title = "批量管理", Command = Tracks.ShowBatchCommand });
        Shell?.ActionSheets.ShowActionSheet(actions);
    }
}
