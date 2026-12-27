using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace KugouAvaloniaPlayer.Controls;

/// <summary>
/// Keeps a Windows Snap Layout WndProc attachment alive only while the target button
/// is attached to the host window's visual tree and explicitly enabled.
/// </summary>
internal sealed class WindowsSnapLayoutScope : IDisposable
{
    private readonly Button _maximizeButton;
    private readonly Func<IDisposable> _attachAction;
    private readonly Func<bool> _isButtonAttachedToHost;
    private IDisposable? _activeAttachment;
    private bool _isEnabled;
    private bool _disposed;

    public WindowsSnapLayoutScope(
        Window window,
        Button maximizeButton,
        Func<Window, Button, IDisposable> attachFactory,
        bool isEnabled = true)
        : this(
            maximizeButton,
            CreateAttachAction(window, maximizeButton, attachFactory),
            CreateAttachmentProbe(window, maximizeButton),
            isEnabled)
    {
    }

    internal WindowsSnapLayoutScope(
        Button maximizeButton,
        Func<IDisposable> attachAction,
        Func<bool> isButtonAttachedToHost,
        bool isEnabled = true)
    {
        ArgumentNullException.ThrowIfNull(maximizeButton);
        ArgumentNullException.ThrowIfNull(attachAction);
        ArgumentNullException.ThrowIfNull(isButtonAttachedToHost);

        _maximizeButton = maximizeButton;
        _attachAction = attachAction;
        _isButtonAttachedToHost = isButtonAttachedToHost;
        _isEnabled = isEnabled;

        _maximizeButton.AttachedToVisualTree += OnButtonAttachedToVisualTree;
        _maximizeButton.DetachedFromVisualTree += OnButtonDetachedFromVisualTree;

        SyncAttachment();
    }

    public bool IsAttached => _activeAttachment is not null;

    public void SetEnabled(bool isEnabled)
    {
        if (_disposed || _isEnabled == isEnabled)
            return;

        _isEnabled = isEnabled;
        SyncAttachment();
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _maximizeButton.AttachedToVisualTree -= OnButtonAttachedToVisualTree;
        _maximizeButton.DetachedFromVisualTree -= OnButtonDetachedFromVisualTree;
        DetachActive();
    }

    internal static bool IsAttachedToWindow(Window window, Button maximizeButton) =>
        maximizeButton.IsAttachedToVisualTree() &&
        ReferenceEquals(TopLevel.GetTopLevel(maximizeButton), window);

    internal void SyncAttachment()
    {
        if (_disposed || !_isEnabled || !_isButtonAttachedToHost())
        {
            DetachActive();
            return;
        }

        _activeAttachment ??= _attachAction();
    }

    private static Func<IDisposable> CreateAttachAction(
        Window window,
        Button maximizeButton,
        Func<Window, Button, IDisposable> attachFactory)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(maximizeButton);
        ArgumentNullException.ThrowIfNull(attachFactory);
        return () => attachFactory(window, maximizeButton);
    }

    private static Func<bool> CreateAttachmentProbe(Window window, Button maximizeButton)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(maximizeButton);
        return () => IsAttachedToWindow(window, maximizeButton);
    }

    private void OnButtonAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        SyncAttachment();
    }

    private void OnButtonDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        DetachActive();
    }

    private void DetachActive()
    {
        var attachment = _activeAttachment;
        _activeAttachment = null;
        attachment?.Dispose();
    }
}
