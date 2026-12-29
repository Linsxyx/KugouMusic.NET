using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using KaMusic.Mobile.Controls.Core;
using KaMusic.Mobile.Controls.Player;
using KugouAvaloniaPlayer.ViewModels;
using Vela.Avalonia.Controls;

namespace KaMusic.Mobile.Views.Core;

public partial class MobileDailyRecommendView : UserControl
{
    private static readonly string[] ChineseWeekdays = ["星期日", "星期一", "星期二", "星期三", "星期四", "星期五", "星期六"];

    public static readonly IMultiValueConverter SubtitleWithCount = new FuncMultiValueConverter<object, string>(values =>
    {
        var items = values.ToArray();
        var subtitle = items.ElementAtOrDefault(0) as string ?? "今天为你精选的好音乐";
        var count = items.ElementAtOrDefault(1) is int n ? n : 0;
        return count > 0 ? $"{subtitle} · {count} 首" : subtitle;
    });

    private readonly ImmersiveDetailScrollController _scrollChrome;

    public MobileDailyRecommendView()
    {
        InitializeComponent();
        _scrollChrome = new ImmersiveDetailScrollController(
            this,
            Tracks,
            TopChrome,
            HeaderBlur,
            HeroContent,
            SheetHeader,
            fallbackHeroHeight: 272,
            navigation: () => this.FindAncestorOfType<MobileMainView>()?.Shell.Navigation);
        UpdateEditorialDate();
        this.Observe<DailyRecommendViewModel>(model => model.Songs, UpdateHeroCovers);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateEditorialDate();
        _scrollChrome.Attach();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _scrollChrome.Detach();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnErrorBannerRetry(object? sender, RoutedEventArgs e)
    {
        if (DataContext is DailyRecommendViewModel vm)
            vm.ClearLoadError();
    }

    private void UpdateEditorialDate()
    {
        var now = DateTime.Now;
        DayWatermark.Text = now.Day.ToString("00");
        FullDateLabel.Text = $"{now.Month:00} / {now.Day:00} · {ChineseWeekdays[(int)now.DayOfWeek]}";
    }

    private void UpdateHeroCovers(DailyRecommendViewModel model)
    {
        var first = model.Songs.ElementAtOrDefault(0);
        var second = model.Songs.ElementAtOrDefault(1);
        var third = model.Songs.ElementAtOrDefault(2);

        CenterCover.DataContext = first;
        LeftCover.DataContext = second;
        LeftCoverFrame.IsVisible = second is not null;
        RightCover.DataContext = third;
        RightCoverFrame.IsVisible = third is not null;
    }

    private void GoBack(object? sender, RoutedEventArgs e)
    {
        if (this.FindAncestorOfType<MobileMainView>() is { } view)
            view.Shell.Navigation.PopPage();
    }

    private void ShowMore(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not DailyRecommendViewModel model || this.FindAncestorOfType<MobileMainView>() is not { } view)
            return;

        var items = new List<VelaActionSheetItem>
        {
            new()
            {
                Title = "刷新每日推荐",
                OnClick = () =>
                {
                    if (model.RefreshDailyRecommendationsCommand.CanExecute(null))
                        model.RefreshDailyRecommendationsCommand.Execute(null);
                }
            }
        };
        if (model.Songs.Count > 0)
        {
            items.Add(new()
            {
                Title = "随机播放全部",
                Icon = PlayerIcons.Shuffle,
                OnClick = () => Tracks.ShuffleCommand.Execute(null)
            });
            items.Add(new()
            {
                Title = "批量管理",
                OnClick = () => Tracks.ShowBatchCommand.Execute(null)
            });
        }

        view.Shell.ActionSheets.ShowActionSheet(items);
    }
}
