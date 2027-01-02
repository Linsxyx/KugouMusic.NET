using KaMusic.Cli.Graphics;

namespace KaMusic.Cli.Tui;

// 终端界面配色：支持深浅默认主题以及 Transparent / Nord / Dracula / Gruvbox 终端预设。

internal enum TerminalThemePreset
{
    Default,
    Transparent,
    Nord,
    Dracula,
    Gruvbox
}

internal sealed class Theme
{
    public bool IsLight { get; init; }
    public bool IsTransparent { get; init; }
    public Rgb Accent { get; set; } = Rgb.FromHex(0x3BA4FF);
    public Rgb Text { get; init; } = Rgb.FromHex(0xE6E8EB);
    public Rgb Muted { get; init; } = Rgb.FromHex(0x8A9099);
    public Rgb Faint { get; init; } = Rgb.FromHex(0x4A505A);
    public Rgb Border { get; init; } = Rgb.FromHex(0x3A404A);
    public Rgb Playing { get; init; } = Rgb.FromHex(0x4ADE80);
    public Rgb Warning { get; init; } = Rgb.FromHex(0xFBBF24);
    public Rgb Error { get; init; } = Rgb.FromHex(0xF87171);
    public Rgb SelectionBg { get; init; } = Rgb.FromHex(0x1E3A5F);
    public Rgb SelectionDimBg { get; init; } = Rgb.FromHex(0x252A33);
    public Rgb? CanvasBg { get; init; }
    public Rgb? PanelBg { get; init; } = Rgb.FromHex(0x16191F);
    public Rgb InputBg { get; init; } = Rgb.FromHex(0x22262E);
    public Rgb InputFocusBg { get; init; } = Rgb.FromHex(0x2B3240);

    public static Theme Dark { get; } = new();

    public static Theme Light { get; } = new()
    {
        IsLight = true,
        Accent = Rgb.FromHex(0x0969DA),
        Text = Rgb.FromHex(0x1F2328),
        Muted = Rgb.FromHex(0x525B66),
        Faint = Rgb.FromHex(0x7A838E),
        Border = Rgb.FromHex(0xAEB7C2),
        Playing = Rgb.FromHex(0x116E33),
        Warning = Rgb.FromHex(0x9A4807),
        Error = Rgb.FromHex(0xCF222E),
        SelectionBg = Rgb.FromHex(0xCCE2FF),
        SelectionDimBg = Rgb.FromHex(0xE6ECF2),
        CanvasBg = null,
        PanelBg = Rgb.FromHex(0xF6F8FA),
        InputBg = Rgb.FromHex(0xEAEFF5),
        InputFocusBg = Rgb.FromHex(0xDCE8F8)
    };

    public static Theme TransparentDark { get; } = new()
    {
        IsLight = false,
        IsTransparent = true,
        Accent = Rgb.FromHex(0x58B8FF),
        Text = Rgb.FromHex(0xECEFF4),
        Muted = Rgb.FromHex(0x9AA5B4),
        Faint = Rgb.FromHex(0x5C6773),
        Border = Rgb.FromHex(0x4C566A),
        Playing = Rgb.FromHex(0x4ADE80),
        Warning = Rgb.FromHex(0xFBBF24),
        Error = Rgb.FromHex(0xF87171),
        SelectionBg = Rgb.FromHex(0x1E3A5F),
        SelectionDimBg = Rgb.FromHex(0x2A323D),
        CanvasBg = null,
        PanelBg = null,
        InputBg = Rgb.FromHex(0x22262E),
        InputFocusBg = Rgb.FromHex(0x2B3240)
    };

    public static Theme TransparentLight { get; } = new()
    {
        IsLight = true,
        IsTransparent = true,
        Accent = Rgb.FromHex(0x0969DA),
        Text = Rgb.FromHex(0x1F2328),
        Muted = Rgb.FromHex(0x525B66),
        Faint = Rgb.FromHex(0x7A838E),
        Border = Rgb.FromHex(0x94A3B8),
        Playing = Rgb.FromHex(0x116E33),
        Warning = Rgb.FromHex(0x9A4807),
        Error = Rgb.FromHex(0xCF222E),
        SelectionBg = Rgb.FromHex(0xCCE2FF),
        SelectionDimBg = Rgb.FromHex(0xE2E8F0),
        CanvasBg = null,
        PanelBg = null,
        InputBg = Rgb.FromHex(0xEAEFF5),
        InputFocusBg = Rgb.FromHex(0xDCE8F8)
    };

    public static Theme Nord { get; } = new()
    {
        IsLight = false,
        Accent = Rgb.FromHex(0x88C0D0),
        Text = Rgb.FromHex(0xECEFF4),
        Muted = Rgb.FromHex(0x9FAAC0),
        Faint = Rgb.FromHex(0x616E88),
        Border = Rgb.FromHex(0x4C566A),
        Playing = Rgb.FromHex(0xA3BE8C),
        Warning = Rgb.FromHex(0xEBCB8B),
        Error = Rgb.FromHex(0xBF616A),
        SelectionBg = Rgb.FromHex(0x3B4252),
        SelectionDimBg = Rgb.FromHex(0x353B49),
        CanvasBg = Rgb.FromHex(0x2E3440),
        PanelBg = Rgb.FromHex(0x272C36),
        InputBg = Rgb.FromHex(0x3B4252),
        InputFocusBg = Rgb.FromHex(0x434C5E)
    };

    public static Theme Dracula { get; } = new()
    {
        IsLight = false,
        Accent = Rgb.FromHex(0xBD93F9),
        Text = Rgb.FromHex(0xF8F8F2),
        Muted = Rgb.FromHex(0x9AA2C7),
        Faint = Rgb.FromHex(0x6272A4),
        Border = Rgb.FromHex(0x44475A),
        Playing = Rgb.FromHex(0x50FA7B),
        Warning = Rgb.FromHex(0xF1FA8C),
        Error = Rgb.FromHex(0xFF5555),
        SelectionBg = Rgb.FromHex(0x44475A),
        SelectionDimBg = Rgb.FromHex(0x343746),
        CanvasBg = Rgb.FromHex(0x282A36),
        PanelBg = Rgb.FromHex(0x21222C),
        InputBg = Rgb.FromHex(0x343746),
        InputFocusBg = Rgb.FromHex(0x44475A)
    };

    public static Theme Gruvbox { get; } = new()
    {
        IsLight = false,
        Accent = Rgb.FromHex(0xFABD2F),
        Text = Rgb.FromHex(0xEBDBB2),
        Muted = Rgb.FromHex(0xBDAE93),
        Faint = Rgb.FromHex(0x7C6F64),
        Border = Rgb.FromHex(0x504945),
        Playing = Rgb.FromHex(0xB8BB26),
        Warning = Rgb.FromHex(0xFE8019),
        Error = Rgb.FromHex(0xFB4934),
        SelectionBg = Rgb.FromHex(0x504945),
        SelectionDimBg = Rgb.FromHex(0x3C3836),
        CanvasBg = Rgb.FromHex(0x282828),
        PanelBg = Rgb.FromHex(0x1D2021),
        InputBg = Rgb.FromHex(0x3C3836),
        InputFocusBg = Rgb.FromHex(0x504945)
    };

    public static Theme For(TerminalThemeKind kind, TerminalThemePreset preset = TerminalThemePreset.Default) =>
        preset switch
        {
            TerminalThemePreset.Transparent => kind == TerminalThemeKind.Light ? TransparentLight : TransparentDark,
            TerminalThemePreset.Nord => Nord,
            TerminalThemePreset.Dracula => Dracula,
            TerminalThemePreset.Gruvbox => Gruvbox,
            _ => kind == TerminalThemeKind.Light ? Light : Dark
        };

    public static string DisplayName(TerminalThemePreset preset) => preset switch
    {
        TerminalThemePreset.Transparent => "透明 (Transparent)",
        TerminalThemePreset.Nord => "Nord",
        TerminalThemePreset.Dracula => "Dracula",
        TerminalThemePreset.Gruvbox => "Gruvbox",
        _ => "默认 (Default)"
    };

    /// <summary>
    ///     将封面提取的动态强调色适配到当前浅/深色背景，避免在浅底过亮或深底过暗。
    /// </summary>
    public Rgb AdaptAccent(Rgb accent)
    {
        if (IsLight)
        {
            if (accent.Luminance > 0.42f)
            {
                var amount = Math.Clamp((accent.Luminance - 0.42f) * 1.35f + 0.12f, 0f, 0.72f);
                return accent.Mix(Rgb.FromHex(0x161B22), amount);
            }

            return accent;
        }

        return accent.Luminance < 0.45f
            ? accent.Mix(new Rgb(255, 255, 255), 0.45f - accent.Luminance + 0.15f)
            : accent;
    }

    /// <summary>
    ///     为实色高亮块（如按钮、激活标签）选择高对比度前景色。
    /// </summary>
    public Rgb ContrastFg(Rgb background) =>
        background.Luminance > 0.45f ? Rgb.FromHex(0x161B22) : Rgb.FromHex(0xF6F8FA);

    public CellStyle TextStyle => new(Text);
    public CellStyle MutedStyle => new(Muted);
    public CellStyle FaintStyle => new(Faint);
    public CellStyle BorderStyle => new(Border);
    public CellStyle AccentStyle => new(Accent);
    public CellStyle Bold => new(Text, Attr: TextAttr.Bold);
    public CellStyle AccentBold => new(Accent, Attr: TextAttr.Bold);
}
