using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using KaMusic.Core.Contracts;
using KugouAvaloniaPlayer.Controls;
using KugouAvaloniaPlayer.ViewModels;
using Serilog;
using Vela.Avalonia.Controls;
using Vela.Avalonia.Tokens;

namespace KugouAvaloniaPlayer.Services;

/// <summary>
///     桌面端本地音乐库专用轻量弹窗：音频规格信息详情弹窗 + 统一源管理与黑名单弹窗。
/// </summary>
internal static class LocalLibraryDesktopDialogs
{
    public static void ShowAudioSpecDialog(IKugouDialogManager dialogManager, SongItem song)
    {
        var grid = new Grid
        {
            ColumnDefinitions = ColumnDefinitions.Parse("104,*"),
            RowSpacing = 8,
            ColumnSpacing = 12,
            Width = 440
        };

        var row = 0;
        void AddRow(string label, string value, bool wrap = false)
        {
            if (string.IsNullOrWhiteSpace(value))
                return;

            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

            var lbl = new TextBlock
            {
                Text = label,
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Top
            };
            lbl[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("VelaTextSecondaryBrush");
            Grid.SetRow(lbl, row);
            Grid.SetColumn(lbl, 0);

            var val = new SelectableTextBlock
            {
                Text = value,
                FontSize = 12.5,
                TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
                VerticalAlignment = VerticalAlignment.Top
            };
            Grid.SetRow(val, row);
            Grid.SetColumn(val, 1);

            grid.Children.Add(lbl);
            grid.Children.Add(val);
            row++;
        }

        AddRow("曲目标题", song.Name, wrap: true);
        AddRow("表演艺术家", song.Singer, wrap: true);
        if (!string.IsNullOrWhiteSpace(song.AlbumArtist) && !string.Equals(song.AlbumArtist, song.Singer, StringComparison.Ordinal))
            AddRow("专辑艺术家", song.AlbumArtist, wrap: true);
        AddRow("所属专辑", string.IsNullOrWhiteSpace(song.AlbumName) ? "未分专辑" : song.AlbumName, wrap: true);
        if (song.Year > 0)
            AddRow("发行年份", song.Year.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(song.Genre))
            AddRow("流派", song.Genre);
        if (song.TrackNumber > 0 || song.DiscNumber > 1)
        {
            var discText = song.DiscNumber > 1 || !string.IsNullOrWhiteSpace(song.DiscSubtitle)
                ? $"Disc {song.DiscNumber}" + (string.IsNullOrWhiteSpace(song.DiscSubtitle) ? "" : $" ({song.DiscSubtitle})") + " · "
                : "";
            AddRow("碟片与音轨", $"{discText}#{song.TrackNumber}");
        }

        AddRow("音质档位", song.HasAudioBadge ? $"{song.AudioBadgeText} · {song.AudioSpecSummary}" : song.AudioSpecSummary, wrap: true);
        AddRow("声道布局", song.ChannelsText);
        if (song.DurationSeconds > 0)
        {
            var ts = TimeSpan.FromSeconds(song.DurationSeconds);
            AddRow("曲目时长", ts.TotalHours >= 1 ? ts.ToString(@"h\:mm\:ss") : ts.ToString(@"m\:ss"));
        }

        if (song.FileSize > 0)
            AddRow("文件大小", song.FileSizeText);
        if (song.ReplayGainTrackDb.HasValue || song.ReplayGainAlbumDb.HasValue)
        {
            var rgTrack = song.ReplayGainTrackDb.HasValue ? $"单曲 {song.ReplayGainTrackDb.Value:+0.00;-0.00;0.00} dB" : "";
            var rgAlbum = song.ReplayGainAlbumDb.HasValue ? $"专辑 {song.ReplayGainAlbumDb.Value:+0.00;-0.00;0.00} dB" : "";
            AddRow("ReplayGain", string.Join("  /  ", new[] { rgTrack, rgAlbum }.Where(s => !string.IsNullOrEmpty(s))));
        }

        AddRow("来源类型", song.IsJellyfinTrack ? "Jellyfin 远程媒体库" : "本地音频文件");
        if (!string.IsNullOrWhiteSpace(song.LocalFilePath))
            AddRow("路径 / 标识", song.LocalFilePath, wrap: true);

        var body = new StackPanel
        {
            Spacing = 14,
            Children = { grid }
        };

        var canRevealInFileManager = !song.IsJellyfinTrack &&
                                     !string.IsNullOrWhiteSpace(song.LocalFilePath) &&
                                     !LocalMediaAccess.IsContentUri(song.LocalFilePath) &&
                                     File.Exists(song.LocalFilePath);

        var builder = dialogManager.CreateDialog()
            .WithTitle("音频规格信息")
            .WithContent(body)
            .WithActionButton("关闭", _ => { }, true, "Accent", "EscapeDialogCancelButton");

        if (canRevealInFileManager)
        {
            var targetPath = song.LocalFilePath!;
            builder.WithActionButton(
                OperatingSystem.IsMacOS() ? "在访达中显示" : "打开文件位置",
                _ => RevealInFileManager(targetPath),
                true,
                "Basic");
        }

        builder.TryShow();
    }

    public static void ShowSourceManagerDialog(IKugouDialogManager dialogManager, LocalMusicLibraryViewModel viewModel)
    {
        var root = new StackPanel
        {
            Spacing = 14,
            Width = 560,
            DataContext = viewModel
        };

        // 顶部快捷操作栏
        var actionBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8
        };

        var addFolderBtn = new Button
        {
            Classes = { "primary", "sm" },
            Content = "添加本地目录",
            Command = viewModel.ImportLocalFolderCommand
        };
        var addJellyfinBtn = new Button
        {
            Classes = { "secondary", "sm" },
            Content = "连接 Jellyfin",
            Command = viewModel.ImportJellyfinLibraryCommand
        };
        var cleanMissingBtn = new Button
        {
            Classes = { "secondary", "sm" },
            Content = $"清理失效记录 ({viewModel.MissingTrackCount})",
            IsVisible = viewModel.MissingTrackCount > 0,
            Command = viewModel.CleanMissingTracksCommand
        };
        actionBar.Children.Add(addFolderBtn);
        actionBar.Children.Add(addJellyfinBtn);
        actionBar.Children.Add(cleanMissingBtn);
        root.Children.Add(actionBar);

        // 桌面端可选 FileSystemWatcher 开关（默认关闭）
        var watcherCard = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 10),
            BorderThickness = new Thickness(1)
        };
        watcherCard[!Border.BackgroundProperty] = new DynamicResourceExtension("KugouAmbientControlSurfaceBrush");
        watcherCard[!Border.BorderBrushProperty] = new DynamicResourceExtension("VelaBorderSubtleBrush");

        var watcherGrid = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("*,Auto"), ColumnSpacing = 12 };
        var watcherLabels = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        watcherLabels.Children.Add(new TextBlock
        {
            Text = "实时监听本地目录变更（实验性，默认关闭）",
            FontSize = 13,
            FontWeight = FontWeight.SemiBold
        });
        var watcherDesc = new TextBlock
        {
            Text = "开启后自动防抖增量同步本地增删；若 Linux 触发 inotify 上限会自动降级为手动扫描。",
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap
        };
        watcherDesc[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("VelaTextSecondaryBrush");
        watcherLabels.Children.Add(watcherDesc);

        var watcherToggle = new ToggleSwitch
        {
            OnContent = "开启",
            OffContent = "关闭",
            IsChecked = viewModel.EnableFolderWatcher,
            VerticalAlignment = VerticalAlignment.Center
        };
        watcherToggle.IsCheckedChanged += (_, _) => viewModel.EnableFolderWatcher = watcherToggle.IsChecked == true;
        Grid.SetColumn(watcherToggle, 1);

        watcherGrid.Children.Add(watcherLabels);
        watcherGrid.Children.Add(watcherToggle);
        watcherCard.Child = watcherGrid;
        root.Children.Add(watcherCard);

        // 源列表
        var sourcesHeader = new TextBlock
        {
            Text = $"已连接的曲库源（{viewModel.LibrarySources.Count}）",
            FontSize = 13,
            FontWeight = FontWeight.SemiBold
        };
        root.Children.Add(sourcesHeader);

        var sourcesPanel = new StackPanel { Spacing = 8 };
        if (viewModel.LibrarySources.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = "暂未添加本地目录或 Jellyfin 媒体库。",
                FontSize = 12.5,
                Margin = new Thickness(0, 8)
            };
            empty[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("VelaTextSecondaryBrush");
            sourcesPanel.Children.Add(empty);
        }
        else
        {
            foreach (var src in viewModel.LibrarySources)
                sourcesPanel.Children.Add(BuildSourceRow(src, viewModel));
        }

        // 排除黑名单列表
        if (viewModel.ExcludedFolders.Count > 0)
        {
            var blacklistHeader = new TextBlock
            {
                Text = $"已排除的子目录黑名单（{viewModel.ExcludedFolders.Count}）",
                FontSize = 13,
                FontWeight = FontWeight.SemiBold,
                Margin = new Thickness(0, 8, 0, 0)
            };
            sourcesPanel.Children.Add(blacklistHeader);

            foreach (var excluded in viewModel.ExcludedFolders)
            {
                var row = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("*,Auto"), ColumnSpacing = 8 };
                var text = new TextBlock
                {
                    Text = $"{excluded.SourceName} · {excluded.ExcludedPath}",
                    FontSize = 12,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center
                };
                text[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("VelaTextSecondaryBrush");

                var restoreBtn = new Button
                {
                    Classes = { "secondary", "sm" },
                    Content = "恢复扫描",
                    Command = viewModel.RestoreExcludedFolderCommand,
                    CommandParameter = excluded
                };
                Grid.SetColumn(restoreBtn, 1);

                row.Children.Add(text);
                row.Children.Add(restoreBtn);
                sourcesPanel.Children.Add(row);
            }
        }

        var scroll = new ScrollViewer
        {
            MaxHeight = 320,
            Content = sourcesPanel
        };
        root.Children.Add(scroll);

        dialogManager.CreateDialog()
            .WithTitle("曲库源管理")
            .WithContent(root)
            .WithActionButton("完成", _ => { }, true, "Accent", "EscapeDialogCancelButton")
            .TryShow();
    }

    private static Border BuildSourceRow(LocalSourceItem src, LocalMusicLibraryViewModel viewModel)
    {
        var border = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 10),
            BorderThickness = new Thickness(1)
        };
        border[!Border.BackgroundProperty] = new DynamicResourceExtension("KugouAmbientControlSurfaceBrush");
        border[!Border.BorderBrushProperty] = new DynamicResourceExtension("VelaBorderSubtleBrush");

        var grid = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("*,Auto"), ColumnSpacing = 12 };

        var info = new StackPanel { Spacing = 3 };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        titleRow.Children.Add(new TextBlock
        {
            Text = src.Name,
            FontSize = 13.5,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });
        titleRow.Children.Add(new VelaBadge
        {
            Content = src.KindLabel,
            Tone = src.IsJellyfin ? VelaBadgeTone.Accent : VelaBadgeTone.Info,
            Size = VelaControlSize.Small,
            IsPill = true
        });
        if (src.IsOffline)
        {
            titleRow.Children.Add(new VelaBadge
            {
                Content = "离线",
                Tone = VelaBadgeTone.Warning,
                Size = VelaControlSize.Small,
                IsPill = true
            });
        }

        var pathText = new TextBlock
        {
            Text = src.RootRef,
            FontSize = 11.5,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        pathText[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("VelaTextMutedBrush");

        var statusText = new TextBlock
        {
            Text = $"{src.StatusText} · {src.LastScanText}",
            FontSize = 11.5
        };
        statusText[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("VelaTextSecondaryBrush");

        info.Children.Add(titleRow);
        info.Children.Add(pathText);
        info.Children.Add(statusText);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };
        actions.Children.Add(new Button
        {
            Classes = { "secondary", "sm" },
            Content = "增量同步",
            Command = viewModel.RefreshSingleSourceCommand,
            CommandParameter = src
        });
        actions.Children.Add(new Button
        {
            Classes = { "ghost", "sm" },
            Content = "全量重扫",
            Command = viewModel.ForceRescanSingleSourceCommand,
            CommandParameter = src
        });
        actions.Children.Add(new Button
        {
            Classes = { "ghost", "sm" },
            Content = "移除",
            Command = viewModel.RemoveSourceCommand,
            CommandParameter = src
        });
        Grid.SetColumn(actions, 1);

        grid.Children.Add(info);
        grid.Children.Add(actions);
        border.Child = grid;
        return border;
    }

    private static void RevealInFileManager(string filePath)
    {
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                Process.Start(new ProcessStartInfo("open") { ArgumentList = { "-R", filePath }, UseShellExecute = false });
            }
            else if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo("explorer.exe") { Arguments = $"/select,\"{filePath}\"", UseShellExecute = false });
            }
            else
            {
                var dir = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrWhiteSpace(dir))
                    Process.Start(new ProcessStartInfo("xdg-open") { ArgumentList = { dir }, UseShellExecute = false });
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "无法打开本地文件所在目录 path={Path}", filePath);
        }
    }
}
