using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Input;
using Avalonia.Interactivity;
using KugouAvaloniaPlayer.ViewModels;
using Vela.Avalonia.Controls;

namespace KugouAvaloniaPlayer.Behaviors;

/// <summary>
/// 音频播放进度条拖拽提交行为：按下和拖拽期间仅预览时间与滑块位置，松开或失去捕获时才提交真实跳转。
/// </summary>
public sealed class ProgressSeekBehavior
{
    private static readonly ConditionalWeakTable<VelaElasticSlider, DragAttachment> Attachments = new();

    public static readonly AttachedProperty<PlayerViewModel?> PlayerProperty =
        AvaloniaProperty.RegisterAttached<ProgressSeekBehavior, VelaElasticSlider, PlayerViewModel?>("Player");

    static ProgressSeekBehavior()
    {
        PlayerProperty.Changed.AddClassHandler<VelaElasticSlider>(OnPlayerChanged);
    }

    private ProgressSeekBehavior()
    {
    }

    public static void SetPlayer(AvaloniaObject element, PlayerViewModel? value)
    {
        element.SetValue(PlayerProperty, value);
    }

    public static PlayerViewModel? GetPlayer(AvaloniaObject element)
    {
        return element.GetValue(PlayerProperty);
    }

    private static void OnPlayerChanged(VelaElasticSlider slider, AvaloniaPropertyChangedEventArgs args)
    {
        if (Attachments.TryGetValue(slider, out var existing))
        {
            existing.Detach();
            Attachments.Remove(slider);
        }

        if (args.NewValue is PlayerViewModel player)
        {
            var attachment = new DragAttachment(slider, player);
            Attachments.Add(slider, attachment);
            attachment.Attach();
        }
    }

    private sealed class DragAttachment(VelaElasticSlider slider, PlayerViewModel player)
    {
        private bool _isDragging;

        public void Attach()
        {
            slider.AddHandler(InputElement.PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel,
                handledEventsToo: true);
            slider.AddHandler(InputElement.PointerReleasedEvent, OnPointerReleased, RoutingStrategies.Bubble,
                handledEventsToo: true);
            slider.AddHandler(InputElement.PointerCaptureLostEvent, OnPointerCaptureLost, RoutingStrategies.Bubble,
                handledEventsToo: true);
            slider.DetachedFromVisualTree += OnDetachedFromVisualTree;
        }

        public void Detach()
        {
            slider.RemoveHandler(InputElement.PointerPressedEvent, OnPointerPressed);
            slider.RemoveHandler(InputElement.PointerReleasedEvent, OnPointerReleased);
            slider.RemoveHandler(InputElement.PointerCaptureLostEvent, OnPointerCaptureLost);
            slider.DetachedFromVisualTree -= OnDetachedFromVisualTree;

            if (_isDragging)
            {
                _isDragging = false;
                player.CancelProgressDrag();
            }
        }

        private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (!slider.IsEffectivelyEnabled || !e.GetCurrentPoint(slider).Properties.IsLeftButtonPressed)
                return;

            _isDragging = true;
            player.BeginProgressDrag();
        }

        private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
        {
            CommitIfDragging();
        }

        private void OnPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
        {
            CommitIfDragging();
        }

        private void OnDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
        {
            if (!_isDragging)
                return;

            _isDragging = false;
            player.CancelProgressDrag();
        }

        private void CommitIfDragging()
        {
            if (!_isDragging)
                return;

            _isDragging = false;
            player.CommitProgressDrag(slider.Value);
        }
    }
}
