using System;
using System.Collections.Generic;

// 声明式主题专属设置项契约：允许每个原创主题自描述分段选择、开关与滑块，由主题壳子动态生成 UI 控件

namespace KugouAvaloniaPlayer.Views.NowPlayingThemes;

public abstract record ThemeOptionDescriptor(string Key, string Label, string? Subtitle = null);

public sealed record ThemeSegmentedOption(
    string Key,
    string Label,
    IReadOnlyList<string> Choices,
    Func<int> GetSelectedIndex,
    Action<int> SetSelectedIndex,
    string? Subtitle = null) : ThemeOptionDescriptor(Key, Label, Subtitle);

public sealed record ThemeToggleOption(
    string Key,
    string Label,
    Func<bool> GetValue,
    Action<bool> SetValue,
    string? Subtitle = null) : ThemeOptionDescriptor(Key, Label, Subtitle);

public sealed record ThemeSliderOption(
    string Key,
    string Label,
    double Minimum,
    double Maximum,
    double Step,
    Func<double> GetValue,
    Action<double> SetValue,
    Func<double, string>? FormatValue = null,
    string? Subtitle = null) : ThemeOptionDescriptor(Key, Label, Subtitle);
