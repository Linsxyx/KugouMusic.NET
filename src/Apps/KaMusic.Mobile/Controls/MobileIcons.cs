using Avalonia.Media;

namespace KaMusic.Mobile.Controls;

public static class MobileIcons
{
    public static StreamGeometry MusicNote { get; } = StreamGeometry.Parse(
        "M9 3.5C9 2.7 9.6 2 10.4 2H18.5C19.3 2 20 2.7 20 3.5V6.5H12V17.5C12 20 9.9 22 7 22C4.1 22 2 20.2 2 17.7C2 15.1 4.3 13 7.2 13C7.8 13 8.5 13.1 9 13.3Z");
    public static Geometry MoreVertical { get; } = Geometry.Parse(
        "M2 0A2 2 0 1 1 2 4A2 2 0 1 1 2 0ZM2 8A2 2 0 1 1 2 12A2 2 0 1 1 2 8ZM2 16A2 2 0 1 1 2 20A2 2 0 1 1 2 16Z");
    public static Geometry Discover { get; } = Geometry.Parse(
        "M12 1A11 11 0 1 0 12 23A11 11 0 1 0 12 1ZM17.6 6.4L14 14L6.4 17.6L10 10ZM12 10.8A1.2 1.2 0 1 0 12 13.2A1.2 1.2 0 1 0 12 10.8Z");
    public static Geometry Radio { get; } = Geometry.Parse(
        "M1 10H4V14H1ZM6 5H9V19H6ZM11 1H14V23H11ZM16 7H19V17H16ZM21 10H24V14H21Z");
    public static Geometry Library { get; } = Geometry.Parse(
        "M2 3H6V21H2ZM8 3H12V21H8ZM14 4L18 3L23 20L19 21Z");
    public static Geometry Profile { get; } = Geometry.Parse(
        "M12 2A5 5 0 1 0 12 12A5 5 0 1 0 12 2ZM2 22C2 11 22 11 22 22Z");
}
