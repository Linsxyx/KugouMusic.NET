namespace KaMusic.Cli.Models;

// 与桌面端保持一致的 10 段均衡器预设曲线。
internal static class TerminalEqualizerPresets
{
    public const string FlatName = "原声";
    public const string CustomName = "自定义";

    public static readonly string[] CycleOrder =
    [
        FlatName,
        "流行",
        "摇滚",
        "爵士",
        "古典",
        "嘻哈",
        "布鲁斯",
        "电子音乐",
        "金属"
    ];

    public static string NormalizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return FlatName;

        if (string.Equals(name, CustomName, StringComparison.Ordinal))
            return CustomName;

        return Array.IndexOf(CycleOrder, name) >= 0 ? name : FlatName;
    }

    public static float[] GetGains(string? preset) => preset switch
    {
        "流行" => [-2f, 0f, -5.0f, -1.0f, 0f, 0.0f, 0f, -3.0f, 0f, 0f],
        "摇滚" => [4.0f, 1.0f, -2.0f, 0f, 0f, -2.0f, 0f, -2.0f, 1.0f, 4.0f],
        "爵士" => [0f, 0f, 0f, -1.0f, -1.0f, -3.0f, 0f, 0f, 0f, 0f],
        "古典" => [0.0f, 0.0f, 0.0f, 0.0f, 1.0f, 3.0f, 1.0f, 6.0f, 2.0f, 6.0f],
        "嘻哈" => [3.0f, 0f, -3.0f, 0f, 0f, -3.0f, 0f, 0.0f, 0f, 2.0f],
        "布鲁斯" => [2.0f, 2.0f, -6.0f, -2.0f, 3.0f, 1.0f, 0f, 1.0f, 0f, 2.0f],
        "电子音乐" => [3.0f, 1.0f, -1.0f, 0f, 0f, -3.0f, 0f, 0f, 0f, 0f],
        "金属" => [2.0f, 0f, 0f, -1.0f, -1.0f, -4.0f, 0f, 0f, 0f, 0f],
        _ => [0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f]
    };
}
