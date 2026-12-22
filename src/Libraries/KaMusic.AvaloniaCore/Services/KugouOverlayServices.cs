using System;
using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;

namespace KugouAvaloniaPlayer.Services;

public interface IKugouToast
{
    void Dismiss();
}

public interface IKugouToastManager
{
    KugouToastBuilder CreateToast();
    void Dismiss(IKugouToast? toast);
}

public sealed class KugouToastBuilder(Func<KugouToastBuilder, IKugouToast> enqueue)
{
    private readonly List<(object ButtonContent, Action<IKugouToast> OnClick, bool DismissOnClick)> _actions = [];

    public string Title { get; private set; } = string.Empty;
    public string? Description { get; private set; }
    public Control? CustomContent { get; private set; }
    public NotificationType Type { get; private set; } = NotificationType.Information;
    public TimeSpan Duration { get; private set; }
    public bool DismissOnClick { get; private set; }
    public IReadOnlyList<(object ButtonContent, Action<IKugouToast> OnClick, bool DismissOnClick)> Actions => _actions;

    public KugouToastBuilder OfType(NotificationType type)
    {
        Type = type;
        return this;
    }

    public KugouToastBuilder WithTitle(string title)
    {
        Title = title;
        return this;
    }

    public KugouToastBuilder WithContent(object? content)
    {
        if (content is Control ctrl)
            CustomContent = ctrl;
        else if (content is not null)
            Description = content.ToString();
        return this;
    }

    public KugouToastBuilder WithActionButton(object buttonContent, Action<IKugouToast> onClick, bool dismissOnClick = true)
    {
        _actions.Add((buttonContent, onClick, dismissOnClick));
        return this;
    }

    public KugouToastDismissBuilder Dismiss() => new(this);

    internal void SetDuration(TimeSpan duration) => Duration = duration;
    internal void SetDismissOnClick() => DismissOnClick = true;

    public IKugouToast Queue() => enqueue(this);
}

public readonly struct KugouToastDismissBuilder(KugouToastBuilder builder)
{
    public KugouToastBuilder After(TimeSpan delay)
    {
        builder.SetDuration(delay);
        return builder;
    }

    public KugouToastBuilder ByClicking()
    {
        builder.SetDismissOnClick();
        return builder;
    }
}

public interface IKugouDialog
{
    void Dismiss();
}

public sealed class KugouDialogManagerEventArgs(IKugouDialog dialog) : EventArgs
{
    public IKugouDialog Dialog { get; } = dialog;
}

public interface IKugouDialogManager
{
    event EventHandler<KugouDialogManagerEventArgs>? OnDialogShown;
    event EventHandler<KugouDialogManagerEventArgs>? OnDialogDismissed;

    KugouDialogBuilder CreateDialog();
    void DismissDialog();
    bool TryDismissDialog(IKugouDialog? dialog);
}

public sealed class KugouDialogBuilder(IKugouDialogManager manager, Func<KugouDialogBuilder, bool> show)
{
    private readonly List<(object Content, Action<IKugouDialog> OnClick, bool DismissOnClick, string[] Classes)> _buttons = [];

    public IKugouDialog Dialog { get; } = new KugouDialogHandle(manager);
    public string? Title { get; private set; }
    public object? Content { get; private set; }
    public Func<IKugouDialog, object>? ViewModelFactory { get; private set; }
    public NotificationType? Type { get; private set; }
    public bool CardBackground { get; private set; } = true;
    public Action<IKugouDialog>? Dismissed { get; private set; }
    public IReadOnlyList<(object Content, Action<IKugouDialog> OnClick, bool DismissOnClick, string[] Classes)> Buttons => _buttons;

    public KugouDialogBuilder OfType(NotificationType type)
    {
        Type = type;
        return this;
    }

    public KugouDialogBuilder WithTitle(string title)
    {
        Title = title;
        return this;
    }

    public KugouDialogBuilder WithContent(object? content)
    {
        Content = content;
        return this;
    }

    public KugouDialogBuilder WithViewModel(Func<IKugouDialog, object> factory)
    {
        ViewModelFactory = factory;
        return this;
    }

    public KugouDialogBuilder ShowCardBackground(bool show)
    {
        CardBackground = show;
        return this;
    }

    public KugouDialogBuilder OnDismissed(Action<IKugouDialog> callback)
    {
        Dismissed = callback;
        return this;
    }

    public KugouDialogBuilder WithActionButton(
        object buttonContent,
        Action<IKugouDialog> onClick,
        bool dismissOnClick = true,
        params string[] classes)
    {
        _buttons.Add((buttonContent, onClick, dismissOnClick, classes));
        return this;
    }

    public bool TryShow() => show(this);
}

internal sealed class KugouDialogHandle(IKugouDialogManager manager) : IKugouDialog
{
    public void Dismiss() => manager.TryDismissDialog(this);
}
