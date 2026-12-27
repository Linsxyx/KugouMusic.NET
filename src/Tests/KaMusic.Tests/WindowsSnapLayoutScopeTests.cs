using Avalonia.Controls;
using Avalonia.VisualTree;
using KugouAvaloniaPlayer.Controls;

namespace KaMusic.Tests;

public sealed class WindowsSnapLayoutScopeTests
{
    [Fact]
    public void DetachedButton_DoesNotAttachUntilInVisualTreeAndEnabled()
    {
        var button = new Button();
        var isAttachedToHost = false;
        var attachCount = 0;
        var disposeCount = 0;

        // Avalonia 12 detached visuals still report IsEffectivelyVisible == true;
        // the scope must rely on actual visual-tree attachment instead.
        Assert.False(button.IsAttachedToVisualTree());
        Assert.True(button.IsEffectivelyVisible);

        using var scope = new WindowsSnapLayoutScope(
            button,
            () =>
            {
                attachCount++;
                return new TrackingDisposable(() => disposeCount++);
            },
            () => isAttachedToHost,
            isEnabled: false);

        Assert.False(scope.IsAttached);
        Assert.Equal(0, attachCount);

        // Enabling while still detached from visual tree (e.g. before template applies) must not attach.
        scope.SetEnabled(true);
        Assert.False(scope.IsAttached);
        Assert.Equal(0, attachCount);

        // Once the button enters the host window's visual tree, attaching happens once.
        isAttachedToHost = true;
        scope.SyncAttachment();
        scope.SyncAttachment();
        Assert.True(scope.IsAttached);
        Assert.Equal(1, attachCount);
        Assert.Equal(0, disposeCount);

        // Closing the overlay disables the hook immediately.
        scope.SetEnabled(false);
        Assert.False(scope.IsAttached);
        Assert.Equal(1, disposeCount);

        // Reopening while already in visual tree re-attaches cleanly.
        scope.SetEnabled(true);
        Assert.True(scope.IsAttached);
        Assert.Equal(2, attachCount);

        // Detaching from visual tree disposes the hook immediately.
        isAttachedToHost = false;
        scope.SyncAttachment();
        Assert.False(scope.IsAttached);
        Assert.Equal(2, disposeCount);
    }

    [Fact]
    public void Dispose_DetachesActiveAttachmentAndBlocksFurtherAttachments()
    {
        var button = new Button();
        var isAttachedToHost = true;
        var attachCount = 0;
        var disposeCount = 0;

        var scope = new WindowsSnapLayoutScope(
            button,
            () =>
            {
                attachCount++;
                return new TrackingDisposable(() => disposeCount++);
            },
            () => isAttachedToHost,
            isEnabled: true);

        Assert.True(scope.IsAttached);
        Assert.Equal(1, attachCount);

        scope.Dispose();
        scope.Dispose();

        Assert.False(scope.IsAttached);
        Assert.Equal(1, disposeCount);

        scope.SetEnabled(false);
        scope.SetEnabled(true);
        scope.SyncAttachment();
        Assert.False(scope.IsAttached);
        Assert.Equal(1, attachCount);
    }

    private sealed class TrackingDisposable(Action onDispose) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            onDispose();
        }
    }
}
