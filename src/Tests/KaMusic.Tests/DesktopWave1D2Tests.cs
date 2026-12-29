using System.Text.Json;
using System.Text.RegularExpressions;
using AvaloniaLyrics;
using AvaloniaSilkEffects;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;

namespace KaMusic.Tests;

public sealed class DesktopWave1D2Tests
{
    private static readonly string RepoRoot = FindRepoRoot();
    private static readonly string DesktopAppDir = Path.Combine(RepoRoot, "src", "Apps", "KugouAvaloniaPlayer");

    [Fact]
    public void AppSettings_AppAccent_DefaultsToBlueAndPreservesLegacyDeserialization()
    {
        var defaults = new AppSettings();
        Assert.Equal("Blue", AppSettings.DefaultAppAccent);
        Assert.Equal("Blue", defaults.AppAccent);

        // Legacy settings JSON without AppAccent must remain backward-compatible and default to Blue.
        const string legacyJson = """{"AppTheme":"Dark","MusicVolume":0.65}""";
        var deserialized = JsonSerializer.Deserialize<AppSettings>(legacyJson);
        Assert.NotNull(deserialized);
        Assert.Equal("Dark", deserialized.AppTheme);
        Assert.Equal("Blue", deserialized.AppAccent);

        // All 6 desktop accents round-trip cleanly.
        string[] desktopAccents = ["Violet", "Blue", "Green", "Amber", "Orange", "Coral"];
        foreach (var accent in desktopAccents)
        {
            var settings = new AppSettings { AppAccent = accent };
            var json = JsonSerializer.Serialize(settings);
            var restored = JsonSerializer.Deserialize<AppSettings>(json);
            Assert.NotNull(restored);
            Assert.Equal(accent, restored.AppAccent);
        }
    }

    [Fact]
    public void AppFontService_RemovesFluentThemeFontResourceKey()
    {
        Assert.Null(typeof(AppFontService).GetField("FluentThemeFontResourceKey"));
        Assert.Equal("AppDefaultFontFamily", AppFontService.ResourceKey);
    }

    [Fact]
    public void DesktopBackgroundSuspension_TogglesSilkAndLyricsCleanly()
    {
        try
        {
            SilkEffectControl.SetApplicationBackgrounded(true);
            LyricRenderingState.SetBackgroundSuspended(true);
            Assert.True(LyricRenderingState.IsBackgroundSuspended);

            SilkEffectControl.SetApplicationBackgrounded(false);
            LyricRenderingState.SetBackgroundSuspended(false);
            Assert.False(LyricRenderingState.IsBackgroundSuspended);
        }
        finally
        {
            SilkEffectControl.SetApplicationBackgrounded(false);
            LyricRenderingState.SetBackgroundSuspended(false);
        }
    }

    [Fact]
    public void DesktopApp_DropsFluentThemeAndAdoptsVela035Cleanly()
    {
        var csproj = ReadDesktopFile("KugouAvaloniaPlayer.csproj");
        Assert.DoesNotContain("Avalonia.Themes.Fluent", csproj, StringComparison.Ordinal);

        var appAxaml = ReadDesktopFile("App.axaml");
        Assert.DoesNotContain("FluentTheme", appAxaml, StringComparison.Ordinal);
        Assert.DoesNotContain("ContentControlThemeFontFamily", appAxaml, StringComparison.Ordinal);
        Assert.Contains("SurfaceProfile=\"Ambient\"", appAxaml, StringComparison.Ordinal);
        Assert.Contains("CoverThumbnailConverter", appAxaml, StringComparison.Ordinal);

        var eqAxaml = ReadDesktopFile("Views", "EqSettingsView.axaml");
        Assert.DoesNotContain("NumericUpDown", eqAxaml, StringComparison.Ordinal);
        Assert.Contains("VelaScrubInput", eqAxaml, StringComparison.Ordinal);
        Assert.Contains("Minimum=\"-15\"", eqAxaml, StringComparison.Ordinal);
        Assert.Contains("Maximum=\"15\"", eqAxaml, StringComparison.Ordinal);
        Assert.Contains("Step=\"0.5\"", eqAxaml, StringComparison.Ordinal);

        var compat = ReadDesktopFile("Styles", "VelaCompatResources.axaml");
        Assert.DoesNotContain("TransparentFlyoutPresenterTheme", compat, StringComparison.Ordinal);
        Assert.DoesNotContain("Transitions\" Value=\"{x:Null}\"", compat, StringComparison.Ordinal);
        Assert.DoesNotContain("PART_SelectionBar", compat, StringComparison.Ordinal);
        Assert.DoesNotContain("MediumAnimationDuration", compat, StringComparison.Ordinal);
        Assert.DoesNotContain("ShortAnimationDuration", compat, StringComparison.Ordinal);
        Assert.DoesNotContain("x:Key=\"IsLight\"", compat, StringComparison.Ordinal);
        Assert.DoesNotContain("x:Key=\"IsDark\"", compat, StringComparison.Ordinal);
        Assert.DoesNotContain("KugouGlassHeroSurfaceBrush", compat, StringComparison.Ordinal);
        Assert.DoesNotContain("KugouGlassPanelSurfaceBrush", compat, StringComparison.Ordinal);
        Assert.DoesNotContain("KugouGlassSidebarSurfaceBrush", compat, StringComparison.Ordinal);
        Assert.Contains("Button.WindowControlsButton.snap-hover", compat, StringComparison.Ordinal);

        Assert.False(File.Exists(Path.Combine(DesktopAppDir, "Styles", "NowPlayingGlassStyles.axaml")));

        var songListStyles = ReadDesktopFile("Styles", "SongListStyles.axaml");
        Assert.DoesNotContain("SongListItemShell:pressed", songListStyles, StringComparison.Ordinal);

        var glassCard = ReadDesktopFile("Controls", "KugouGlassCard.cs");
        Assert.DoesNotContain("IsAnimatedProperty", glassCard, StringComparison.Ordinal);

        var windowCs = ReadDesktopFile("Controls", "KugouWindow.cs");
        Assert.Contains("VelaWindow.AttachWindowsSnapLayout", windowCs, StringComparison.Ordinal);
        Assert.Contains("WindowsSnapLayoutScope", windowCs, StringComparison.Ordinal);
        Assert.DoesNotContain("GetProperty(nameof(Button.IsPointerOver))", windowCs, StringComparison.Ordinal);
        Assert.Contains("OnMacTitleBarPointerPressed", windowCs, StringComparison.Ordinal);
    }

    [Fact]
    public void DesktopViews_EnforceWave1D2UxA11ySuspensionAndTypedDataTemplates()
    {
        var mainWindowAxaml = ReadDesktopFile("Views", "MainWindow.axaml");
        Assert.Contains("PageCacheMode=\"KeepAlive\"", mainWindowAxaml, StringComparison.Ordinal);
        Assert.Contains("CoverThumbnailConverter", mainWindowAxaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.Name=\"打开设置\"", mainWindowAxaml, StringComparison.Ordinal);

        var mainWindowCs = ReadDesktopFile("Views", "MainWindow.axaml.cs");
        Assert.DoesNotContain("position is { X: 0, Y: 0 }", mainWindowCs, StringComparison.Ordinal);
        Assert.DoesNotContain("VelaAppLifecycle.SetBackgroundSuspended", mainWindowCs, StringComparison.Ordinal);
        Assert.Contains("SilkEffectControl.SetApplicationBackgrounded", mainWindowCs, StringComparison.Ordinal);
        Assert.Contains("LyricRenderingState.SetBackgroundSuspended", mainWindowCs, StringComparison.Ordinal);
        Assert.Contains("SetBackgroundExecutionState", mainWindowCs, StringComparison.Ordinal);
        Assert.Contains("TrimMemory(MemoryTrimSeverity.UiHidden)", mainWindowCs, StringComparison.Ordinal);
        Assert.Contains("IsInteractiveInputFocused", mainWindowCs, StringComparison.Ordinal);
        Assert.Contains("case Key.Space:", mainWindowCs, StringComparison.Ordinal);
        Assert.Contains("case Key.M:", mainWindowCs, StringComparison.Ordinal);

        var nowPlayingAxaml = ReadDesktopFile("Views", "NowPlayingView.axaml");
        Assert.DoesNotContain("FoliaBackground.LastError", nowPlayingAxaml, StringComparison.Ordinal);
        Assert.Contains(".paper-light", nowPlayingAxaml, StringComparison.Ordinal);
        Assert.Contains("Button.NowPlayingWinBtn.snap-hover", nowPlayingAxaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.Name=\"收起播放页\"", nowPlayingAxaml, StringComparison.Ordinal);

        var nowPlayingCs = ReadDesktopFile("Views", "NowPlayingView.axaml.cs");
        Assert.Contains("SetVisualizerConsumerActive", nowPlayingCs, StringComparison.Ordinal);
        Assert.Contains("VelaWindow.AttachWindowsSnapLayout", nowPlayingCs, StringComparison.Ordinal);
        Assert.Contains("WindowsSnapLayoutScope", nowPlayingCs, StringComparison.Ordinal);
        Assert.Contains("KomaColorModeKey", nowPlayingCs, StringComparison.Ordinal);

        var queueAxaml = ReadDesktopFile("Controls", "PlaybackQueueControl.axaml");
        Assert.Contains("HoldToClearButton", queueAxaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Player.ClearQueueCommand", queueAxaml, StringComparison.Ordinal);

        var holdAxaml = ReadDesktopFile("Controls", "HoldToClearButton.axaml");
        Assert.Contains("x:Name=\"FillClip\"", holdAxaml, StringComparison.Ordinal);
        Assert.Contains("ClipToBounds=\"True\"", holdAxaml, StringComparison.Ordinal);

        var holdCs = ReadDesktopFile("Controls", "HoldToClearButton.axaml.cs");
        Assert.DoesNotContain("RectangleGeometry", holdCs, StringComparison.Ordinal);
        Assert.Contains("FillClip.Width =", holdCs, StringComparison.Ordinal);

        var queueCs = ReadDesktopFile("Controls", "PlaybackQueueControl.axaml.cs");
        Assert.Contains("CaptureClearQueueUndoSnapshot", queueCs, StringComparison.Ordinal);
        Assert.Contains("RestoreQueueSnapshotAsync", queueCs, StringComparison.Ordinal);

        var detailAxaml = ReadDesktopFile("Controls", "SongCollectionDetailView.axaml");
        Assert.Contains("CollectionHeroCustomScrim", detailAxaml, StringComparison.Ordinal);
        Assert.Contains("VelaEmptyState", detailAxaml, StringComparison.Ordinal);
        Assert.Contains("VelaSkeleton", detailAxaml, StringComparison.Ordinal);
        Assert.Contains("ShowInlineErrorBanner", detailAxaml, StringComparison.Ordinal);

        var appearanceAxaml = ReadDesktopFile("Views", "Settings", "AppearanceSection.axaml");
        Assert.Contains("AppAccentOptions", appearanceAxaml, StringComparison.Ordinal);
        Assert.Contains("SelectAppAccentCommand", appearanceAxaml, StringComparison.Ordinal);

        // Every <DataTemplate> in the Desktop app must declare DataType / x:DataType for AOT-safe compiled bindings.
        var untypedRegex = new Regex(@"<DataTemplate\s*>", RegexOptions.CultureInvariant);
        foreach (var axamlPath in Directory.EnumerateFiles(DesktopAppDir, "*.axaml", SearchOption.AllDirectories))
        {
            var content = File.ReadAllText(axamlPath);
            Assert.False(
                untypedRegex.IsMatch(content),
                $"Found untyped <DataTemplate> in {Path.GetRelativePath(RepoRoot, axamlPath)}");
        }
    }

    [Theory]
    [InlineData("GlobalShortcutService.Windows.cs", "Key.PageUp => 0x21,")]
    [InlineData("GlobalShortcutService.Windows.cs", "Key.PageDown => 0x22,")]
    [InlineData("GlobalShortcutService.Windows.cs", "Key.End => 0x23,")]
    [InlineData("GlobalShortcutService.Windows.cs", "Key.Home => 0x24,")]
    [InlineData("GlobalShortcutService.Windows.cs", "Key.Insert => 0x2D,")]
    [InlineData("GlobalShortcutService.Windows.cs", ">= Avalonia.Input.Key.F1 and <= Avalonia.Input.Key.F24 =>")]
    [InlineData("GlobalShortcutService.Linux.cs", "Key.Home => new IntPtr(0xFF50),")]
    [InlineData("GlobalShortcutService.Linux.cs", "Key.PageUp => new IntPtr(0xFF55),")]
    [InlineData("GlobalShortcutService.Linux.cs", "Key.PageDown => new IntPtr(0xFF56),")]
    [InlineData("GlobalShortcutService.Linux.cs", "Key.End => new IntPtr(0xFF57),")]
    [InlineData("GlobalShortcutService.Linux.cs", "Key.Insert => new IntPtr(0xFF63),")]
    public void GlobalShortcutService_MapsNavigationAndFunctionKeys(string fileName, string mapping)
    {
        var source = ReadDesktopFile("Services", "GlobalShortcutService", fileName);
        Assert.Contains(mapping, source, StringComparison.Ordinal);
    }

    [Fact]
    public void WindowsTaskbarNativeBuild_EnforcesStaticCrtAndBackgroundClockInterpolation()
    {
        var taskbarServiceCs = ReadDesktopFile("Services", "TaskbarLyricsService.Windows.cs");
        Assert.Contains("nameof(PlayerViewModel.FloatingLyricPosition)", taskbarServiceCs, StringComparison.Ordinal);
        Assert.Contains("nameof(PlayerViewModel.IsBuffering)", taskbarServiceCs, StringComparison.Ordinal);
        Assert.Contains("_player.CurrentPlaybackPositionSeconds * 1000d", taskbarServiceCs, StringComparison.Ordinal);
        Assert.DoesNotContain("_player.CurrentPositionSeconds * 1000d", taskbarServiceCs, StringComparison.Ordinal);

        var mainWindowCs = ReadDesktopFile("Views", "MainWindow.axaml.cs");
        Assert.Contains("hasBackgroundInterpolatedLyricConsumer:", mainWindowCs, StringComparison.Ordinal);
        Assert.Contains("nameof(MainWindowViewModel.IsTaskbarLyricsEnabled)", mainWindowCs, StringComparison.Ordinal);

        var cmakeLists = File.ReadAllText(Path.Combine(RepoRoot, "src", "Native", "KugouTaskbarLyricsNative", "CMakeLists.txt"));
        var cmakeNonCommentLines = string.Join(
            '\n',
            cmakeLists.Split('\n').Where(static line => !line.TrimStart().StartsWith('#')));
        Assert.Contains("CMAKE_MSVC_RUNTIME_LIBRARY", cmakeNonCommentLines, StringComparison.Ordinal);
        Assert.Contains("MultiThreaded$<$<CONFIG:Debug>:Debug>", cmakeNonCommentLines, StringComparison.Ordinal);
        Assert.DoesNotContain("/MT", cmakeNonCommentLines, StringComparison.Ordinal);

        var cargoConfigPath = Path.Combine(RepoRoot, "src", "Native", "KugouTaskbarNative", ".cargo", "config.toml");
        Assert.True(File.Exists(cargoConfigPath), $"Expected Rust static CRT config at: {cargoConfigPath}");
        var cargoConfig = File.ReadAllText(cargoConfigPath);
        Assert.Contains("x86_64-pc-windows-msvc", cargoConfig, StringComparison.Ordinal);
        Assert.Contains("aarch64-pc-windows-msvc", cargoConfig, StringComparison.Ordinal);
        Assert.Contains("target-feature=+crt-static", cargoConfig, StringComparison.Ordinal);

        var buildScript = File.ReadAllText(Path.Combine(RepoRoot, ".github", "scripts", "build-windows-native.ps1"));
        Assert.Contains("Assert-NoVcRuntimeImports -FilePath $destDll", buildScript, StringComparison.Ordinal);
        Assert.Contains("Assert-NoVcRuntimeImports -FilePath $destExe", buildScript, StringComparison.Ordinal);

        var vcHelperCs = ReadDesktopFile("Services", "WindowsVcRedistHelper.cs");
        Assert.Contains("https://aka.ms/vc14/vc_redist.x64.exe", vcHelperCs, StringComparison.Ordinal);
        Assert.Contains("https://aka.ms/vc14/vc_redist.arm64.exe", vcHelperCs, StringComparison.Ordinal);
        Assert.Contains("TryPromptOnNativeLoadFailure", mainWindowCs, StringComparison.Ordinal);
        Assert.Contains("TryPromptOnProcessExitCode", taskbarServiceCs, StringComparison.Ordinal);
    }

    [Fact]
    public void StartupAutoPlaySetting_RoundTripsAotJsonAndWiresDesktopStartupSequence()
    {
        var defaults = new KugouAvaloniaPlayer.Models.AppSettings();
        Assert.False(defaults.AutoPlayOnStartup);

        var enabled = new KugouAvaloniaPlayer.Models.AppSettings { AutoPlayOnStartup = true };
        var json = System.Text.Json.JsonSerializer.Serialize(
            enabled,
            KugouAvaloniaPlayer.Services.AppSettingsJsonContext.Default.AppSettings);
        Assert.Contains("\"AutoPlayOnStartup\":true", json, StringComparison.Ordinal);
        var restored = System.Text.Json.JsonSerializer.Deserialize(
            json,
            KugouAvaloniaPlayer.Services.AppSettingsJsonContext.Default.AppSettings);
        Assert.NotNull(restored);
        Assert.True(restored.AutoPlayOnStartup);

        var playbackSection = ReadDesktopFile("Views", "Settings", "PlaybackSection.axaml");
        Assert.Contains("AutoPlayOnStartup", playbackSection, StringComparison.Ordinal);
        Assert.Contains("启动后自动播放", playbackSection, StringComparison.Ordinal);

        var mainWindowVm = ReadDesktopFile("ViewModels", "MainWindowViewModel.cs");
        Assert.Contains("_startupDailyRecommendReady", mainWindowVm, StringComparison.Ordinal);
        Assert.Contains("Player.TryAutoPlayOnStartupAsync", mainWindowVm, StringComparison.Ordinal);
    }

    private static string ReadDesktopFile(params string[] relativeParts)
    {
        var fullPath = Path.Combine([DesktopAppDir, .. relativeParts]);
        Assert.True(File.Exists(fullPath), $"Expected desktop file not found: {fullPath}");
        return File.ReadAllText(fullPath);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "KugouMusic.NET.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate KugouMusic.NET.slnx from test output directory.");
    }
}
