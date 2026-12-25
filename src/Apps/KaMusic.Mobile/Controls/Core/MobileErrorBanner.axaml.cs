using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace KaMusic.Mobile.Controls.Core;

public partial class MobileErrorBanner : UserControl
{
    public static readonly StyledProperty<string> TitleProperty =
        AvaloniaProperty.Register<MobileErrorBanner, string>(nameof(Title), "加载失败");

    public static readonly StyledProperty<string?> MessageProperty =
        AvaloniaProperty.Register<MobileErrorBanner, string?>(nameof(Message));

    public static readonly StyledProperty<string> RetryTextProperty =
        AvaloniaProperty.Register<MobileErrorBanner, string>(nameof(RetryText), "重试");

    public static readonly StyledProperty<ICommand?> RetryCommandProperty =
        AvaloniaProperty.Register<MobileErrorBanner, ICommand?>(nameof(RetryCommand));

    public static readonly StyledProperty<object?> RetryCommandParameterProperty =
        AvaloniaProperty.Register<MobileErrorBanner, object?>(nameof(RetryCommandParameter));

    public string Title { get => GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string? Message { get => GetValue(MessageProperty); set => SetValue(MessageProperty, value); }
    public string RetryText { get => GetValue(RetryTextProperty); set => SetValue(RetryTextProperty, value); }
    public ICommand? RetryCommand { get => GetValue(RetryCommandProperty); set => SetValue(RetryCommandProperty, value); }
    public object? RetryCommandParameter { get => GetValue(RetryCommandParameterProperty); set => SetValue(RetryCommandParameterProperty, value); }

    public event EventHandler<RoutedEventArgs>? RetryClicked;

    public MobileErrorBanner() => InitializeComponent();

    private void OnRetryClick(object? sender, RoutedEventArgs e) => RetryClicked?.Invoke(this, e);
}
