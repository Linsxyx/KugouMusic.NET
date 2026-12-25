using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Data.Converters;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using KaMusic.Mobile.Controls.Player;
using KaMusic.Mobile.Services;
using KugouAvaloniaPlayer.ViewModels;
using Vela.Avalonia.Controls;

namespace KaMusic.Mobile.Views.Core;

public partial class MobileDailyRecommendView : UserControl
{
    private static readonly string[] ChineseWeekdays = ["星期日", "星期一", "星期二", "星期三", "星期四", "星期五", "星期六"];
    private MobileToastManager? _toastManager;

    public static readonly IMultiValueConverter SubtitleWithCount = new FuncMultiValueConverter<object, string>(values =>
    {
        var items = values.ToArray();
        var subtitle = items.ElementAtOrDefault(0) as string ?? "今天为你精选的好音乐";
        var count = items.ElementAtOrDefault(1) is int n ? n : 0;
        return count > 0 ? $"{subtitle} · {count} 首" : subtitle;
    });

    public MobileDailyRecommendView()
    {
        InitializeComponent();
        UpdateEditorialDate();
        this.Observe<DailyRecommendViewModel>(model => model.Songs, UpdateHeroCovers);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateEditorialDate();
        ConnectToastManager();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DisconnectToastManager();
        base.OnDetachedFromVisualTree(e);
    }

    private void ConnectToastManager()
    {
        DisconnectToastManager();
        _toastManager = this.FindAncestorOfType<MobileMainView>()?.Shell.ToastManager;
        if (_toastManager is not null)
            _toastManager.ToastQueued += OnToastQueued;
    }

    private void DisconnectToastManager()
    {
        if (_toastManager is not null)
        {
            _toastManager.ToastQueued -= OnToastQueued;
            _toastManager = null;
        }
    }

    private void OnToastQueued(NotificationType type, string? title, string? message)
    {
        if (type is not (NotificationType.Error or NotificationType.Warning) || !IsEffectivelyVisible)
            return;

        DailyErrorBanner.Title = string.IsNullOrWhiteSpace(title) ? "每日推荐加载失败" : title;
        DailyErrorBanner.Message = string.IsNullOrWhiteSpace(message) ? "请检查网络连接后重试" : message;
        DailyErrorBanner.IsVisible = true;
    }

    private void OnErrorBannerRetry(object? sender, RoutedEventArgs e) =>
        DailyErrorBanner.IsVisible = false;

    private void UpdateEditorialDate()
    {
        var now = DateTime.Now;
        DayWatermark.Text = now.Day.ToString("00");
        FullDateLabel.Text = $"{now.Month:00} / {now.Day:00} · {ChineseWeekdays[(int)now.DayOfWeek]}";
    }

    private void UpdateHeroCovers(DailyRecommendViewModel model)
    {
        if (model.Songs.Count > 0)
            DailyErrorBanner.IsVisible = false;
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
