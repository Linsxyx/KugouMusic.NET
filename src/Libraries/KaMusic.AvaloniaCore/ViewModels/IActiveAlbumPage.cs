namespace KugouAvaloniaPlayer.ViewModels;

/// <summary>
///     表示当前页面可能正在展示某张在线专辑的曲目列表，用于同专辑菜单防呆与导航去重。
/// </summary>
public interface IActiveAlbumPage
{
    /// <summary>
    ///     当前展示的在线专辑 ID；非专辑视图或无有效专辑 ID 时返回 0。
    /// </summary>
    long ActiveAlbumId { get; }
}
