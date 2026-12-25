using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using Vela.Avalonia.Controls;

namespace KaMusic.Mobile.Services;

public interface IMobileActionSheetService
{
    void ShowSheet(Control content, VelaBottomSheetOptions? options = null, Action? onClosed = null);
    void ShowActionSheet(IEnumerable<VelaActionSheetItem> items, Control? header = null, string? cancelText = "取消");
    void ShowActionSheet(IEnumerable<VelaActionSheetItem> items, Control? header, string? cancelText, int columns,
        VelaBottomSheetOptions? options = null, Action? onClosed = null);
    void Close();
}

public sealed class MobileActionSheetService : IMobileActionSheetService
{
    private VelaBottomSheetHost? _host;

    public void AttachHost(VelaBottomSheetHost host)
    {
        if (_host != host)
            _host?.Close();
        _host = host;
    }

    public void DetachHost(VelaBottomSheetHost host)
    {
        if (_host != host)
            return;
        _host = null;
        host.Close();
    }

    public void ShowSheet(Control content, VelaBottomSheetOptions? options = null, Action? onClosed = null) =>
        _host?.Show(content, options, onClosed);

    internal bool TryShow(Control content, Action onClosed)
    {
        if (_host is null)
            return false;
        _host.Show(content, onClosed: onClosed);
        return true;
    }

    public void ShowActionSheet(IEnumerable<VelaActionSheetItem> items, Control? header = null,
        string? cancelText = "取消") => _host?.ShowActionSheet(items, header, cancelText);

    public void ShowActionSheet(IEnumerable<VelaActionSheetItem> items, Control? header, string? cancelText,
        int columns, VelaBottomSheetOptions? options = null, Action? onClosed = null) =>
        _host?.ShowActionSheet(items, header, cancelText, columns, options, onClosed);

    public void Close() => _host?.Close();
}

public sealed class MobileToastManager : IKugouToastManager
{
    private VelaToastHost? _host;
    private readonly List<WeakReference<Handle>> _handles = [];

    internal event Action<NotificationType, string?, string?>? ToastQueued;

    public void AttachHost(VelaToastHost host)
    {
        if (_host is not null && _host != host)
            DetachHost(_host);
        _host = host;
    }

    public void DetachHost(VelaToastHost host)
    {
        if (_host != host)
            return;
        _host = null;
        foreach (var weak in _handles)
            if (weak.TryGetTarget(out var handle))
                handle.Dismiss();
        _handles.Clear();
    }

    public void Dismiss(IKugouToast? toast) => toast?.Dismiss();

    public KugouToastBuilder CreateToast() => new(builder =>
    {
        var handle = new Handle();
        void Show()
        {
            if (handle.Dismissed)
                return;
            ToastQueued?.Invoke(builder.Type, builder.Title, builder.Description);
            if (_host is null)
                return;
            var content = builder.CustomContent;
            if (builder.Actions.Count > 0)
            {
                var panel = new StackPanel { Spacing = 6 };
                if (content is not null)
                    panel.Children.Add(content);
                foreach (var (label, onClick, dismiss) in builder.Actions)
                {
                    var button = label as Button ?? new Button { Content = label, Classes = { "secondary" }, MinHeight = 44 };
                    button.Click += (_, _) =>
                    {
                        onClick(handle);
                        if (dismiss)
                            handle.Dismiss();
                    };
                    panel.Children.Add(button);
                }
                content = panel;
            }
            handle.Inner = _host.ShowWithHandle(new VelaToastOptions
            {
                Title = builder.Title,
                Description = builder.Description,
                Content = content,
                DismissOnClick = builder.DismissOnClick,
                Duration = builder.Duration,
                Tone = builder.Type switch
                {
                    NotificationType.Success => VelaToastTone.Success,
                    NotificationType.Warning => VelaToastTone.Warning,
                    NotificationType.Error => VelaToastTone.Danger,
                    _ => VelaToastTone.Info
                }
            });
            _handles.RemoveAll(weak => !weak.TryGetTarget(out _));
            _handles.Add(new(handle));
        }
        if (Dispatcher.UIThread.CheckAccess())
            Show();
        else
            Dispatcher.UIThread.Post(Show);
        return handle;
    });

    private sealed class Handle : IKugouToast
    {
        public IDisposable? Inner { get; set; }
        public bool Dismissed { get; private set; }
        public void Dismiss()
        {
            if (!Dispatcher.UIThread.CheckAccess())
            {
                Dispatcher.UIThread.Post(Dismiss);
                return;
            }
            Dismissed = true;
            Inner?.Dispose();
            Inner = null;
        }
    }
}

public sealed class MobileDialogManager(MobileActionSheetService sheets) : IKugouDialogManager
{
    private VelaDialogHost? _host;
    private IKugouDialog? _active;
    private bool _isPlaylistSheet;

    public event EventHandler<KugouDialogManagerEventArgs>? OnDialogShown;
    public event EventHandler<KugouDialogManagerEventArgs>? OnDialogDismissed;

    public void AttachHost(VelaDialogHost host)
    {
        if (_host is not null && _host != host)
            DetachHost(_host);
        _host = host;
    }

    public void DetachHost(VelaDialogHost host)
    {
        if (_host != host)
            return;
        DismissDialog();
        _host = null;
    }

    public KugouDialogBuilder CreateDialog() => new(this, Show);

    public void DismissDialog() => TryDismissDialog(_active);

    public bool TryDismissDialog(IKugouDialog? dialog)
    {
        if (dialog is null || dialog != _active)
            return false;
        if (!Dispatcher.UIThread.CheckAccess())
            Dispatcher.UIThread.Post(() => TryDismissDialog(dialog));
        else if (_isPlaylistSheet)
            sheets.Close();
        else
            _host?.Close();
        return true;
    }

    private bool Show(KugouDialogBuilder request)
    {
        if (!Dispatcher.UIThread.CheckAccess())
            return Dispatcher.UIThread.Invoke(() => Show(request));
        if (_host is null)
            return false;

        DismissDialog();
        var dialog = request.Dialog;
        var model = request.ViewModelFactory?.Invoke(dialog) ?? request.Content;
        Control body = model switch
        {
            Control control => control,
            string text => new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
            PlaylistProgress progress => new TextBlock { Text = $"{progress.Title}\n{progress.Message}", TextWrapping = TextWrapping.Wrap },
            _ => new ContentControl { Content = model, HorizontalContentAlignment = HorizontalAlignment.Stretch }
        };

        if (request.Buttons.Count > 0)
        {
            var footer = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
            foreach (var (label, onClick, dismiss, classes) in request.Buttons)
            {
                var button = new Button { Content = label, Margin = new Thickness(4), MinHeight = 44, MinWidth = 44 };
                var variant = classes.Any(c =>
                    c.Equals("danger", StringComparison.OrdinalIgnoreCase) ||
                    c.Equals("destructive", StringComparison.OrdinalIgnoreCase))
                    ? "danger"
                    : classes.Any(c =>
                        c.Equals("accent", StringComparison.OrdinalIgnoreCase) ||
                        c.Equals("primary", StringComparison.OrdinalIgnoreCase))
                        ? "primary"
                        : classes.Any(c =>
                            c.Equals("basic", StringComparison.OrdinalIgnoreCase) ||
                            c.Equals("ghost", StringComparison.OrdinalIgnoreCase))
                            ? "ghost"
                            : "secondary";
                button.Classes.Add(variant);
                button.Click += (_, _) =>
                {
                    onClick(dialog);
                    if (dismiss)
                        dialog.Dismiss();
                };
                footer.Children.Add(button);
            }
            body = new StackPanel { Spacing = 14, Children = { body, footer } };
        }

        void Dismissed()
        {
            if (_active == dialog)
                _active = null;
            OnDialogDismissed?.Invoke(this, new(dialog));
            request.Dismissed?.Invoke(dialog);
        }

        _active = dialog;
        _isPlaylistSheet = model is AddToPlaylistDialogViewModel or MultiPlaylistSelectionDialogViewModel
            or SongBatchActionDialogViewModel;
        if (_isPlaylistSheet)
        {
            if (!sheets.TryShow(body, Dismissed))
            {
                _active = null;
                return false;
            }
        }
        else
        {
            var closed = _host.ShowAsync<object>(body, new VelaDialogOptions
            {
                Title = request.Title,
                MaxWidth = 400,
                Tone = request.Type switch
                {
                    NotificationType.Success => VelaDialogTone.Success,
                    NotificationType.Warning => VelaDialogTone.Warning,
                    NotificationType.Error => VelaDialogTone.Danger,
                    _ => VelaDialogTone.Neutral
                }
            });
            _ = NotifyClosedAsync(closed);
        }
        OnDialogShown?.Invoke(this, new(dialog));
        return true;

        async Task NotifyClosedAsync(Task closed)
        {
            await closed;
            Dismissed();
        }
    }
}
