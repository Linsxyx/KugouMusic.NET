using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using KugouAvaloniaPlayer.Controls;
using KugouAvaloniaPlayer.ViewModels;
using Vela.Avalonia.Controls;
using Vela.Avalonia.Tokens;

namespace KugouAvaloniaPlayer.Services;

internal sealed class KugouToastHandle : IKugouToast
{
    private IDisposable? _inner;
    private bool _dismissedBeforeAttach;

    public void Attach(IDisposable inner)
    {
        if (_dismissedBeforeAttach)
        {
            inner.Dispose();
            return;
        }
        _inner = inner;
    }

    public void Dismiss()
    {
        _dismissedBeforeAttach = true;
        _inner?.Dispose();
        _inner = null;
    }
}

public sealed class KugouToastManager : IKugouToastManager
{
    private VelaToastHost? _host;

    public void AttachHost(VelaToastHost host) => _host = host;

    public void DetachHost(VelaToastHost host)
    {
        if (ReferenceEquals(_host, host))
            _host = null;
    }

    public KugouToastBuilder CreateToast() => new(options =>
    {
        var handle = new KugouToastHandle();
        Enqueue(handle, options.Title, options.Description, options.CustomContent, options.Type,
            options.Duration, options.DismissOnClick, options.Actions);
        return handle;
    });

    public void Dismiss(IKugouToast? toast) => toast?.Dismiss();

    private void Enqueue(
        KugouToastHandle handle,
        string title,
        string? description,
        Control? customContent,
        NotificationType type,
        TimeSpan duration,
        bool dismissOnClick,
        IReadOnlyList<(object ButtonContent, Action<IKugouToast> OnClick, bool DismissOnClick)> actions)
    {
        void ShowOnUi()
        {
            if (_host is null)
                return;

            var tone = type switch
            {
                NotificationType.Success => VelaToastTone.Success,
                NotificationType.Warning => VelaToastTone.Warning,
                NotificationType.Error => VelaToastTone.Danger,
                NotificationType.Information => VelaToastTone.Info,
                _ => VelaToastTone.Neutral,
            };

            Control? bodyContent = customContent;
            if (actions.Count > 0)
            {
                var panel = new StackPanel { Spacing = 8 };
                if (bodyContent is not null)
                    panel.Children.Add(bodyContent);

                var btnRow = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Margin = new Thickness(0, 4, 0, 0),
                };

                foreach (var (btnContent, onClick, dismissAfter) in actions)
                {
                    if (btnContent is Button existingBtn)
                    {
                        existingBtn.Click += (_, _) =>
                        {
                            onClick(handle);
                            if (dismissAfter)
                                handle.Dismiss();
                        };
                        btnRow.Children.Add(existingBtn);
                    }
                    else
                    {
                        var velaBtn = new Button
                        {
                            Classes = { "secondary", "sm" },
                            Content = btnContent,
                        };
                        velaBtn.Click += (_, _) =>
                        {
                            onClick(handle);
                            if (dismissAfter)
                                handle.Dismiss();
                        };
                        btnRow.Children.Add(velaBtn);
                    }
                }

                panel.Children.Add(btnRow);
                bodyContent = panel;
            }

            var inner = _host.ShowWithHandle(new VelaToastOptions
            {
                Title = string.IsNullOrWhiteSpace(title) ? "提示" : title,
                Description = description,
                Content = bodyContent,
                Tone = tone,
                Duration = duration,
                DismissOnClick = dismissOnClick,
            });
            handle.Attach(inner);
        }

        if (Dispatcher.UIThread.CheckAccess())
            ShowOnUi();
        else
            Dispatcher.UIThread.Post(ShowOnUi);
    }
}

public sealed class KugouDialogManager : IKugouDialogManager
{
    private VelaDialogHost? _host;
    private IKugouDialog? _activeDialog;

    public event EventHandler<KugouDialogManagerEventArgs>? OnDialogShown;
    public event EventHandler<KugouDialogManagerEventArgs>? OnDialogDismissed;

    public void AttachHost(VelaDialogHost host) => _host = host;

    public void DetachHost(VelaDialogHost host)
    {
        if (ReferenceEquals(_host, host))
            _host = null;
    }

    public KugouDialogBuilder CreateDialog() => new(this, options =>
        Show(options.Dialog, options.Title, options.Content, options.ViewModelFactory, options.Type,
            options.CardBackground, options.Dismissed, options.Buttons));

    public void DismissDialog()
    {
        void CloseOnUi()
        {
            _host?.Close();
        }

        if (Dispatcher.UIThread.CheckAccess())
            CloseOnUi();
        else
            Dispatcher.UIThread.Post(CloseOnUi);
    }

    public bool TryDismissDialog(IKugouDialog? dialog)
    {
        if (dialog is null)
            return false;

        DismissDialog();
        return true;
    }

    private bool Show(
        IKugouDialog dialog,
        string? title,
        object? content,
        Func<IKugouDialog, object>? viewModelFactory,
        NotificationType? type,
        bool showCardBackground,
        Action<IKugouDialog>? onDismissed,
        IReadOnlyList<(object Content, Action<IKugouDialog> OnClick, bool DismissOnClick, string[] Classes)> buttons)
    {
        if (_host is null)
            return false;

        void ShowOnUi()
        {
            if (_host is null)
            {
                onDismissed?.Invoke(dialog);
                return;
            }

            var model = viewModelFactory is not null ? viewModelFactory(dialog) : content;
            var resolved = model switch
            {
                AddToPlaylistDialogViewModel vm => new AddToPlaylistDialog { DataContext = vm },
                SongBatchActionDialogViewModel vm => new SongBatchActionDialog { DataContext = vm },
                MultiPlaylistSelectionDialogViewModel vm => new MultiPlaylistSelectionDialog { DataContext = vm },
                PlaylistProgress progress => CreateProgressContent(progress.Title, progress.Message),
                _ => model
            };
            Control bodyControl = resolved switch
            {
                Control ctrl => ctrl,
                string text => new TextBlock
                {
                    Text = text,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 14,
                    LineHeight = 22,
                },
                not null => new ContentControl { Content = resolved },
                _ => new Border(),
            };

            if (buttons.Count > 0)
            {
                var wrapper = new StackPanel { Spacing = 16 };
                wrapper.Children.Add(bodyControl);

                var footer = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 10,
                };

                Button? cancelButton = null;
                var hasDangerButton = false;

                foreach (var (btnContent, onClick, dismissAfter, classes) in buttons)
                {
                    var isDanger = Array.Exists(classes, c =>
                        c.Equals("Danger", StringComparison.OrdinalIgnoreCase) ||
                        c.Equals("Destructive", StringComparison.OrdinalIgnoreCase));
                    var isAccent = Array.Exists(classes, c =>
                        c.Equals("Accent", StringComparison.OrdinalIgnoreCase) ||
                        c.Equals("Primary", StringComparison.OrdinalIgnoreCase));
                    var isBasic = Array.Exists(classes, c =>
                        c.Equals("Basic", StringComparison.OrdinalIgnoreCase) ||
                        c.Equals("Ghost", StringComparison.OrdinalIgnoreCase));

                    var variant = isDanger ? "danger" : isAccent ? "primary" : isBasic ? "ghost" : "secondary";
                    var btn = new Button
                    {
                        Classes = { variant, "sm" },
                        Content = btnContent,
                        MinWidth = 76,
                    };
                    foreach (var cls in classes)
                    {
                        if (!string.IsNullOrWhiteSpace(cls) && !btn.Classes.Contains(cls))
                            btn.Classes.Add(cls);
                    }

                    if (isDanger)
                        hasDangerButton = true;
                    if (cancelButton is null && btn.Classes.Contains("EscapeDialogCancelButton"))
                        cancelButton = btn;

                    btn.Click += (_, _) =>
                    {
                        onClick(dialog);
                        if (dismissAfter)
                            _host?.Close();
                    };

                    footer.Children.Add(btn);
                }

                if (hasDangerButton && cancelButton is not null)
                {
                    var safeCancelButton = cancelButton;
                    safeCancelButton.AttachedToVisualTree += (_, _) =>
                        Dispatcher.UIThread.Post(() => safeCancelButton.Focus(), DispatcherPriority.Loaded);
                }

                wrapper.Children.Add(footer);
                bodyControl = wrapper;
            }

            var tone = type switch
            {
                NotificationType.Success => VelaDialogTone.Success,
                NotificationType.Warning => VelaDialogTone.Warning,
                NotificationType.Error => VelaDialogTone.Danger,
                NotificationType.Information => VelaDialogTone.Info,
                _ => VelaDialogTone.Neutral,
            };

            var isCustomControl = resolved is Control;
            var options = new VelaDialogOptions
            {
                Title = title,
                MaxWidth = isCustomControl ? double.NaN : 440,
                ShowCloseButton = !string.IsNullOrWhiteSpace(title),
                CloseOnBackdropClick = false,
                Material = showCardBackground ? VelaSurfaceMaterial.GlassCard : VelaSurfaceMaterial.Solid,
                Style = VelaDialogStyle.Standard,
                Tone = tone,
            };

            _activeDialog = dialog;
            OnDialogShown?.Invoke(this, new KugouDialogManagerEventArgs(dialog));

            var task = _host.ShowAsync<object?>(bodyControl, options);
            _ = task.ContinueWith(_ =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (ReferenceEquals(_activeDialog, dialog))
                        _activeDialog = null;
                    OnDialogDismissed?.Invoke(this, new KugouDialogManagerEventArgs(dialog));
                    onDismissed?.Invoke(dialog);
                });
            });
        }

        if (Dispatcher.UIThread.CheckAccess())
            ShowOnUi();
        else
            Dispatcher.UIThread.Post(ShowOnUi);

        return true;
    }

    private static Control CreateProgressContent(string title, string message)
    {
        return new Border
        {
            Padding = new Thickness(20, 18),
            Child = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    new TextBlock
                    {
                        Text = title,
                        FontSize = 18,
                        FontWeight = Avalonia.Media.FontWeight.SemiBold
                    },
                    new StackPanel
                    {
                        Orientation = Avalonia.Layout.Orientation.Horizontal,
                        Spacing = 10,
                        Children =
                        {
                            new KugouLoading
                            {
                                Width = 22,
                                Height = 22,
                                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
                            },
                            new TextBlock
                            {
                                Text = message,
                                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
                            }
                        }
                    }
                }
            }
        };
    }
}
