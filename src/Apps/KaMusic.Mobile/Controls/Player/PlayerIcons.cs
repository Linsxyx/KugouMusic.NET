using Avalonia.Data.Converters;
using Avalonia.Media;
using KugouAvaloniaPlayer.Models;

namespace KaMusic.Mobile.Controls.Player;

public static class PlayerIcons
{
    public static Geometry Play { get; } = Geometry.Parse("M5 3Q5 1 7 2L22 11Q23.5 12 22 13L7 22Q5 23 5 21Z");
    public static Geometry Pause { get; } = Geometry.Parse("M4 2H10V22H4ZM14 2H20V22H14Z");
    public static Geometry Previous { get; } = Geometry.Parse("M2 3H5V21H2ZM21 3V21L6 12Z");
    public static Geometry Next { get; } = Geometry.Parse("M19 3H22V21H19ZM3 3L18 12L3 21Z");
    public static Geometry Queue { get; } = Geometry.Parse("M1 3H23V5.4H1ZM1 10H13V12.4H1ZM1 17H13V19.4H1ZM16 10L24 15L16 20Z");
    public static Geometry Collapse { get; } = Geometry.Parse("M2 6L12 16L22 6L24 8L12 20L0 8Z");
    public static Geometry More { get; } = Geometry.Parse("M1 12A2 2 0 1 0 5 12A2 2 0 1 0 1 12ZM10 12A2 2 0 1 0 14 12A2 2 0 1 0 10 12ZM19 12A2 2 0 1 0 23 12A2 2 0 1 0 19 12Z");
    public static Geometry Remove { get; } = Geometry.Parse("M3 5L5 3L12 10L19 3L21 5L14 12L21 19L19 21L12 14L5 21L3 19L10 12Z");
    public static Geometry Trash { get; } = Geometry.Parse("M2 4H8L9 2H15L16 4H22V6H2ZM4 8H20L19 22H5ZM6.2 10L6.9 20H17.1L17.8 10ZM9 11H11V19H9ZM13 11H15V19H13Z");
    public static Geometry Equalizer { get; } = Geometry.Parse("M2 10H5V20H2ZM8 3H11V20H8ZM14 7H17V20H14ZM20 12H23V20H20Z");
    public static Geometry Moon { get; } = Geometry.Parse("M10 1A11 11 0 1 0 23 14A10 10 0 0 1 10 1ZM7 4A12 12 0 0 0 20 17A9 9 0 1 1 7 4Z");
    public static Geometry Comment { get; } = Geometry.Parse("M5 3H19Q21 3 21 5V15Q21 17 19 17H9.5L4.5 21V17Q3 17 3 15V5Q3 3 5 3ZM5.2 5V15H6.5V17.4L9 15H18.8V5ZM7.5 8H16.5V9.8H7.5ZM7.5 11.4H13.5V13.2H7.5Z");
    public static Geometry ThumbsUp { get; } = Geometry.Parse("M2 10H6V21H2ZM8 10L12.5 3Q14 2 14.6 4L14 9H19.6Q21.5 9 21 11L19.2 19Q18.8 21 16.8 21H8Z");
    public static Geometry Check { get; } = Geometry.Parse("M2 12L4 10L9 15L20 4L22 6L9 19Z");
    private const string HeartShape = "M12 22L3 13C-4 5 6 -2 12 5C18 -2 28 5 21 13Z";
    public static readonly Geometry Heart = Geometry.Parse(HeartShape);
    private static readonly Geometry HeartOutline = Geometry.Parse(HeartShape +
        "M12 19L19.5 11.5C24.5 6 18 1 13.5 6.5L12 8L10.5 6.5C6 1 -0.5 6 4.5 11.5Z");
    private const string LoopShape = "M1 12V9Q1 4 6 4H16V1L22 5L16 9V6H6Q3 6 3 9V12ZM23 12V15Q23 20 18 20H8V23L2 19L8 15V18H18Q21 18 21 15V12Z";
    private static readonly Geometry Loop = Geometry.Parse(LoopShape);
    private static readonly Geometry Single = Geometry.Parse(LoopShape + " M9 10L12 8H13.5V16H11.5V10.8L10 12Z");
    public static readonly Geometry Shuffle = Geometry.Parse("M1 5H4C11 5 13 17 18 17V14L24 18L18 22V19C10 19 9 7 4 7H1ZM1 17H4Q6 17 9 13L10.5 15Q7 19 4 19H1ZM13 9Q16 5 18 5V2L24 6L18 10V7Q17 7 14.5 11Z");

    public static FuncValueConverter<bool, Geometry> PlayPause { get; } = new(playing => playing ? Pause : Play);
    public static FuncValueConverter<bool, Geometry> Favorite { get; } = new(liked => liked ? Heart : HeartOutline);
    public static FuncValueConverter<PlayMode, Geometry> Mode { get; } = new(mode => mode switch
    {
        PlayMode.RepeatOne => Single,
        PlayMode.Shuffle => Shuffle,
        _ => Loop
    });
}
