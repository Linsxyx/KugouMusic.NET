using System;
using System.Collections.Generic;
using Avalonia.Controls;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.ViewModels;

// 声明式播放主题注册契约：集中声明主题元数据、视图工厂、背景管线归属与动态设置项，新增主题无需再改多处硬编码 switch

namespace KugouAvaloniaPlayer.Views.NowPlayingThemes;

public interface INowPlayingThemeDescriptor
{
    NowPlayingThemePreset Preset { get; }
    string Id { get; }
    string DisplayName { get; }
    string SettingsTitle { get; }
    string SettingsSubtitle { get; }
    string ControlBarStyleClass { get; }
    /// <summary>是否依赖宿主层的 Folia 背景（LatentBackgroundControl / 模糊封面）。纯原生一体化 OpenGL 主题为 false。</summary>
    bool UsesFoliaBackdrop { get; }
    /// <summary>是否允许叠加人像模式（仅经典主题支持）。</summary>
    bool SupportsPortraitMode { get; }
    Control CreateView();
    IReadOnlyList<ThemeOptionDescriptor> BuildSettingsOptions(NowPlayingViewModel? viewModel);
}

internal sealed class NowPlayingThemeDescriptor(
    NowPlayingThemePreset preset,
    string id,
    string displayName,
    string settingsTitle,
    string settingsSubtitle,
    string controlBarStyleClass,
    bool usesFoliaBackdrop,
    bool supportsPortraitMode,
    Func<Control> viewFactory,
    Func<NowPlayingViewModel?, IReadOnlyList<ThemeOptionDescriptor>>? optionsFactory = null) : INowPlayingThemeDescriptor
{
    public NowPlayingThemePreset Preset { get; } = preset;
    public string Id { get; } = id;
    public string DisplayName { get; } = displayName;
    public string SettingsTitle { get; } = settingsTitle;
    public string SettingsSubtitle { get; } = settingsSubtitle;
    public string ControlBarStyleClass { get; } = controlBarStyleClass;
    public bool UsesFoliaBackdrop { get; } = usesFoliaBackdrop;
    public bool SupportsPortraitMode { get; } = supportsPortraitMode;

    public Control CreateView() => viewFactory();

    public IReadOnlyList<ThemeOptionDescriptor> BuildSettingsOptions(NowPlayingViewModel? viewModel) =>
        optionsFactory?.Invoke(viewModel) ?? [];
}

/// <summary>
/// 播放主题唯一注册目录：视图实例化、背景层判定、悬浮条风格与设置面板均由该目录数据驱动。
/// </summary>
public static class NowPlayingThemeCatalog
{
    public const string KomaThemeId = "koma";
    public const string KomaColorModeKey = "colorMode";
    public const string KomaCameraIntensityKey = "cameraIntensity";
    public const string KomaPolarityFlipKey = "polarityFlip";
    public const string KomaKineticFxKey = "kineticFx";

    private static readonly IReadOnlyList<INowPlayingThemeDescriptor> AllDescriptors =
    [
        new NowPlayingThemeDescriptor(
            preset: NowPlayingThemePreset.Koma,
            id: KomaThemeId,
            displayName: "帧画",
            settingsTitle: "帧画 设置",
            settingsSubtitle: "原生 OpenGL 平面排版与 3D 运镜",
            controlBarStyleClass: "Koma",
            usesFoliaBackdrop: false,
            supportsPortraitMode: false,
            viewFactory: static () => new KomaNowPlayingThemeView(),
            optionsFactory: static _ => BuildKomaOptions()),
        new NowPlayingThemeDescriptor(
            preset: NowPlayingThemePreset.Tempera,
            id: "tempera",
            displayName: "凝彩",
            settingsTitle: "凝彩 设置",
            settingsSubtitle: "背景材质与沉浸模式",
            controlBarStyleClass: "Tempera",
            usesFoliaBackdrop: true,
            supportsPortraitMode: false,
            viewFactory: static () => new TemperaNowPlayingThemeView(),
            optionsFactory: BuildFoliaBackdropOptions),
        new NowPlayingThemeDescriptor(
            preset: NowPlayingThemePreset.Lumiere,
            id: "lumiere",
            displayName: "绘光",
            settingsTitle: "绘光 设置",
            settingsSubtitle: "背景材质与沉浸模式",
            controlBarStyleClass: "Lumiere",
            usesFoliaBackdrop: true,
            supportsPortraitMode: false,
            viewFactory: static () => new LumiereNowPlayingThemeView(),
            optionsFactory: BuildFoliaBackdropOptions),
        new NowPlayingThemeDescriptor(
            preset: NowPlayingThemePreset.Sonnet,
            id: "sonnet",
            displayName: "十四行诗",
            settingsTitle: "十四行诗 设置",
            settingsSubtitle: "背景材质与沉浸模式",
            controlBarStyleClass: "Sonnet",
            usesFoliaBackdrop: true,
            supportsPortraitMode: false,
            viewFactory: static () => new SonnetNowPlayingThemeView(),
            optionsFactory: BuildFoliaBackdropOptions),
        new NowPlayingThemeDescriptor(
            preset: NowPlayingThemePreset.Pendolo,
            id: "pendolo",
            displayName: "摆钟",
            settingsTitle: "摆钟 设置",
            settingsSubtitle: "背景材质与沉浸模式",
            controlBarStyleClass: "Pendolo",
            usesFoliaBackdrop: false,
            supportsPortraitMode: false,
            viewFactory: static () => new PendoloNowPlayingThemeView()),
        new NowPlayingThemeDescriptor(
            preset: NowPlayingThemePreset.Fume,
            id: "fume",
            displayName: "浮名",
            settingsTitle: "浮名 设置",
            settingsSubtitle: "背景材质与沉浸模式",
            controlBarStyleClass: "Fume",
            usesFoliaBackdrop: true,
            supportsPortraitMode: false,
            viewFactory: static () => new FumeNowPlayingThemeView(),
            optionsFactory: BuildFoliaBackdropOptions),
        new NowPlayingThemeDescriptor(
            preset: NowPlayingThemePreset.Standard,
            id: "standard",
            displayName: "经典",
            settingsTitle: "经典 设置",
            settingsSubtitle: "默认播放页布局",
            controlBarStyleClass: "Standard",
            usesFoliaBackdrop: false,
            supportsPortraitMode: true,
            viewFactory: static () => new StandardNowPlayingThemeView()),
    ];

    public static IReadOnlyList<INowPlayingThemeDescriptor> All => AllDescriptors;

    public static INowPlayingThemeDescriptor Get(NowPlayingThemePreset preset)
    {
        var normalized = NowPlayingThemePresetRegistry.Normalize(preset);
        foreach (var descriptor in AllDescriptors)
        {
            if (descriptor.Preset == normalized)
                return descriptor;
        }
        return AllDescriptors[^1];
    }

    private static IReadOnlyList<ThemeOptionDescriptor> BuildFoliaBackdropOptions(NowPlayingViewModel? vm)
    {
        if (vm is null) return [];
        return
        [
            new ThemeSegmentedOption(
                Key: "foliaBackdrop",
                Label: "背景材质",
                Choices: ["动态材质", "模糊封面"],
                GetSelectedIndex: () => vm.FoliaBackgroundModeIndex,
                SetSelectedIndex: index => vm.FoliaBackgroundModeIndex = index),
        ];
    }

    private static IReadOnlyList<ThemeOptionDescriptor> BuildKomaOptions() =>
    [
        new ThemeSegmentedOption(
            Key: KomaColorModeKey,
            Label: "版画基调",
            Choices: ["纸白版画", "暗墨版画"],
            GetSelectedIndex: static () => ThemeSettingsStore.GetInt(KomaThemeId, KomaColorModeKey, 0, 0, 1),
            SetSelectedIndex: static index => ThemeSettingsStore.SetInt(KomaThemeId, KomaColorModeKey, Math.Clamp(index, 0, 1))),
        new ThemeSliderOption(
            Key: KomaCameraIntensityKey,
            Label: "3D 运镜烈度",
            Subtitle: "调节切镜滚转幅度与变焦速度感",
            Minimum: 0.3,
            Maximum: 1.5,
            Step: 0.1,
            GetValue: static () => ThemeSettingsStore.GetDouble(KomaThemeId, KomaCameraIntensityKey, 1.0, 0.3, 1.5),
            SetValue: static value => ThemeSettingsStore.SetDouble(KomaThemeId, KomaCameraIntensityKey, Math.Clamp(value, 0.3, 1.5)),
            FormatValue: static value => $"{Math.Round(value * 100)}%"),
        new ThemeToggleOption(
            Key: KomaPolarityFlipKey,
            Label: "段落反相切镜",
            Subtitle: "高潮与斜切段落自动黑白极性反相",
            GetValue: static () => ThemeSettingsStore.GetBool(KomaThemeId, KomaPolarityFlipKey, true),
            SetValue: static value => ThemeSettingsStore.SetBool(KomaThemeId, KomaPolarityFlipKey, value)),
        new ThemeToggleOption(
            Key: KomaKineticFxKey,
            Label: "空间碎片与速度线",
            Subtitle: "启用 GPU 实例化 3D 碎片与切镜速度线隧道",
            GetValue: static () => ThemeSettingsStore.GetBool(KomaThemeId, KomaKineticFxKey, true),
            SetValue: static value => ThemeSettingsStore.SetBool(KomaThemeId, KomaKineticFxKey, value)),
    ];
}
