using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using Vela.Avalonia.Controls;
using Vela.Avalonia.Tokens;

namespace KaMusic.Mobile.Services;

/// <summary>Adapts an AppCore overlay model to page navigation, retaining its typed view context.</summary>
public sealed class MobilePage(string title, object model) : PageViewModelBase
{
    public object Model { get; } = model;
    public override string DisplayName => title;
    public override string Icon => "";
}

public sealed class MobileNavigationService : INavigationService, IDisposable
{
    private readonly List<(PageViewModelBase Page, bool Transient)> _details = [];
    private IReadOnlyList<PageViewModelBase> _tabs = [];
    private VelaNavigationStack? _stack;

    public int SelectedTabIndex { get; private set; }
    public PageViewModelBase? CurrentPage => CanGoBack ? _details[^1].Page : _tabs.ElementAtOrDefault(SelectedTabIndex);
    public bool CanGoBack => _details.Count > 0;
    public event Action<PageViewModelBase?>? CurrentPageChanged;

    internal void SetTabs(params PageViewModelBase[] tabs) => _tabs = tabs;

    public void AttachStack(VelaNavigationStack stack)
    {
        if (ReferenceEquals(_stack, stack))
            return;
        if (_stack is not null)
            DetachStack(_stack);
        _stack = stack;
        stack.PopToRoot();
        foreach (var entry in _details)
            stack.Push(BuildDetail(entry.Page));
        stack.Popped += OnPopped;
    }

    public void DetachStack(VelaNavigationStack stack)
    {
        if (!ReferenceEquals(_stack, stack))
            return;
        stack.Popped -= OnPopped;
        _stack = null;
    }

    public void SelectTab(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, _tabs.Count);
        var changed = SelectedTabIndex != index;
        SelectedTabIndex = index;
        if (!PopToRoot() && changed)
            CurrentPageChanged?.Invoke(CurrentPage);
    }

    public void NavigateRoot(PageViewModelBase page)
    {
        for (var i = 0; i < _tabs.Count; i++)
        {
            if (!ReferenceEquals(_tabs[i], page))
                continue;
            SelectTab(i);
            return;
        }
        PopToRoot();
        PushPage(page);
    }

    public void Navigate(PageViewModelBase page) => PushPage(page);
    public void NavigateTransient(PageViewModelBase page) => Push(page, true);
    public void PushPage(PageViewModelBase page) => Push(page, false);
    public bool GoBack() => PopPage();

    private void Push(PageViewModelBase page, bool transient)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => Push(page, transient));
            return;
        }
        if (ReferenceEquals(CurrentPage, page))
            return;
        _stack?.Push(BuildDetail(page));
        _details.Add((page, transient));
        CurrentPageChanged?.Invoke(page);
    }

    private Control BuildDetail(PageViewModelBase page)
    {
        var bar = new VelaNavigationBar
        {
            Title = page.DisplayName, ShowBackButton = true, ApplyTopSafeArea = true,
            UseGlassChrome = true, SurfaceMaterial = VelaSurfaceMaterial.LiquidGlass,
            BackCommand = new RelayCommand(() => PopPage())
        };
        DockPanel.SetDock(bar, Dock.Top);
        var model = page is MobilePage adapter ? adapter.Model : page;
        return new DockPanel
        {
            Classes = { "mobile-detail" },
            DataContext = page,
            Children =
            {
                bar,
                new VelaSafeArea
                {
                    Classes = { "detail" },
                    Edges = VelaSafeAreaEdges.Bottom,
                    AvoidKeyboard = true,
                    Content = model,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    VerticalContentAlignment = VerticalAlignment.Stretch
                }
            }
        };
    }

    public bool PopPage() => _stack?.Pop() ?? TrimTo(_details.Count - 1);
    public bool PopToRoot() => _stack?.PopToRoot() ?? TrimTo(0);

    // Vela handles edge swipes, hardware Back and PopToRoot. All paths report the final depth.
    private void OnPopped(object? sender, object page) => TrimTo(_stack!.Depth - 1);

    private bool TrimTo(int count)
    {
        if (count < 0 || count >= _details.Count)
            return false;
        while (_details.Count > count)
        {
            var entry = _details[^1];
            _details.RemoveAt(_details.Count - 1);
            if (entry.Page is MobilePage { Model: LoginViewModel login })
                login.StopQrPolling();
            if (entry.Page is MobilePage { Model: SearchViewModel search })
                search.IsOpen = false;
            if (entry.Transient)
                (entry.Page as IDisposable)?.Dispose();
        }
        CurrentPageChanged?.Invoke(CurrentPage);
        return true;
    }

    public void Dispose()
    {
        if (_stack is not null)
            DetachStack(_stack);
        TrimTo(0);
    }
}
