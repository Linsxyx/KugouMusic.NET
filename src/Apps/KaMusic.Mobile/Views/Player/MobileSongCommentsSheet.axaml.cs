using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using CommunityToolkit.Mvvm.Input;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Mobile.Views.Player;

public partial class MobileSongCommentsSheet : UserControl
{
    private const double LoadMoreThresholdPx = 280;
    private SongCommentViewModel? _boundVm;

    public MobileSongCommentsSheet()
    {
        InitializeComponent();
        CommentsRefresh.RefreshCommand = new AsyncRelayCommand(
            () => (DataContext as SongCommentViewModel)?.RefreshAsync() ?? Task.CompletedTask);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        if (_boundVm is not null)
            _boundVm.PropertyChanged -= OnViewModelPropertyChanged;

        base.OnDataContextChanged(e);
        _boundVm = DataContext as SongCommentViewModel;

        if (_boundVm is not null)
            _boundVm.PropertyChanged += OnViewModelPropertyChanged;
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        if (_boundVm is not null)
            _boundVm.PropertyChanged -= OnViewModelPropertyChanged;
        _boundVm = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SongCommentViewModel.ReplyTarget) && _boundVm?.IsReplying == true)
            DraftBox.Focus();
        else if (e.PropertyName is nameof(SongCommentViewModel.SelectedOrderIndex) or nameof(SongCommentViewModel.SongTitle))
            CommentsScroll.Offset = new Vector(0, 0);
    }

    private void OnCommentsScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (sender is not ScrollViewer scroll || _boundVm is null)
            return;

        if (!_boundVm.HasMore || _boundVm.IsLoading || _boundVm.IsLoadingMore)
            return;

        var maxOffset = scroll.Extent.Height - scroll.Viewport.Height;
        if (maxOffset <= 0 || scroll.Offset.Y <= 0)
            return;

        if (maxOffset - scroll.Offset.Y <= LoadMoreThresholdPx &&
            _boundVm.LoadMoreCommand.CanExecute(null))
        {
            _ = _boundVm.LoadMoreCommand.ExecuteAsync(null);
        }
    }

    private void OnDraftBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (ImeCompositionHelper.IsComposing(DraftBox) ||
            ImeCompositionHelper.IsComposing(e, TopLevel.GetTopLevel(this)))
        {
            return;
        }

        if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None && _boundVm is { CanSubmit: true })
        {
            e.Handled = true;
            _ = _boundVm.SubmitCommentCommand.ExecuteAsync(null);
        }
    }
}
