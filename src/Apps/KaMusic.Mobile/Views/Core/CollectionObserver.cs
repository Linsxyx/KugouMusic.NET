using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace KaMusic.Mobile.Views.Core;

// Page models can outlive an Android activity. Only observe them while their view is attached.
internal static class CollectionObserver
{
    public static void Observe<T>(this UserControl view, Func<T, INotifyCollectionChanged> source, Action<T> update)
        where T : class
    {
        INotifyCollectionChanged? current = null;
        void Refresh(object? sender, NotifyCollectionChangedEventArgs? args)
        {
            if (view.DataContext is T model)
                update(model);
        }

        void Connect(bool attached)
        {
            if (current is not null)
                current.CollectionChanged -= Refresh;
            current = attached && view.DataContext is T model ? source(model) : null;
            if (current is null)
                return;
            current.CollectionChanged += Refresh;
            Refresh(null, null);
        }

        view.AttachedToVisualTree += (_, _) => Connect(true);
        view.DetachedFromVisualTree += (_, _) => Connect(false);
        view.DataContextChanged += (_, _) => Connect(view.IsAttachedToVisualTree());
    }
}
