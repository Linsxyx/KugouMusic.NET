using System;
using System.Linq;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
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
        private VelaContextMenu? _loopMenu;

        public void Attach()
        {
            slider.AddHandler(InputElement.PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel,
                handledEventsToo: true);
            slider.AddHandler(InputElement.PointerReleasedEvent, OnPointerReleased, RoutingStrategies.Bubble,
                handledEventsToo: true);
            slider.AddHandler(InputElement.PointerCaptureLostEvent, OnPointerCaptureLost, RoutingStrategies.Bubble,
                handledEventsToo: true);
            slider.ContextRequested += OnContextRequested;
            slider.DetachedFromVisualTree += OnDetachedFromVisualTree;
        }

        public void Detach()
        {
            slider.RemoveHandler(InputElement.PointerPressedEvent, OnPointerPressed);
            slider.RemoveHandler(InputElement.PointerReleasedEvent, OnPointerReleased);
            slider.RemoveHandler(InputElement.PointerCaptureLostEvent, OnPointerCaptureLost);
            slider.ContextRequested -= OnContextRequested;
            _loopMenu?.Close();
            slider.DetachedFromVisualTree -= OnDetachedFromVisualTree;

            if (_isDragging)
            {
                _isDragging = false;
                player.CancelProgressDrag();
            }
        }

        private void OnContextRequested(object? sender, ContextRequestedEventArgs e)
        {
            var song = player.CurrentPlayingSong;
            if (song == null || slider.Bounds.Width <= 0 || slider.Maximum <= 0)
                return;

            var track = slider.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Name == "PART_Track");
            var atPointer = e.TryGetPosition((Control?)track ?? slider, out var point);
            var width = track?.Bounds.Width ?? slider.Bounds.Width;
            var seconds = atPointer && width > 0 ? Math.Clamp(point.X / width, 0, 1) * slider.Maximum : slider.Value;
            var time = PlayerViewModel.LoopTime(seconds);
            _loopMenu?.Close();
            _loopMenu = new VelaContextMenu { MenuMinWidth = 196 };
            _loopMenu.Items.Add(new VelaMenuItem
            {
                Header = $"设为起点 A    {time}",
                Command = new RelayCommand(() =>
                {
                    if (song == player.CurrentPlayingSong) player.SetSegmentStart(seconds);
                })
            });
            _loopMenu.Items.Add(new VelaMenuItem
            {
                Header = $"设为终点 B    {time}",
                IsEnabled = player.HasSegmentStart,
                Command = new RelayCommand(() =>
                {
                    if (song == player.CurrentPlayingSong) player.SetSegmentEnd(seconds);
                })
            });
            _loopMenu.Items.Add(new VelaMenuItem
            {
                Header = "取消片段循环",
                IsEnabled = player.HasSegmentStart,
                Command = new RelayCommand(() =>
                {
                    if (song == player.CurrentPlayingSong) player.ClearSegmentLoopCommand.Execute(null);
                })
            });
            _loopMenu.ShowAt(slider, showAtPointer: atPointer);
            e.Handled = true;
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
            _loopMenu?.Close();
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
