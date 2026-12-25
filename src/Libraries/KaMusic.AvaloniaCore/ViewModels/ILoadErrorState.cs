using System.ComponentModel;

namespace KugouAvaloniaPlayer.ViewModels;

/// <summary>
///     结构化的页面级加载失败状态，供移动端内联错误横幅直接绑定，避免跨页面窃听全局 Toast。
/// </summary>
public interface ILoadErrorState : INotifyPropertyChanged
{
    bool HasLoadError { get; }
    string LoadErrorTitle { get; }
    string LoadErrorMessage { get; }
    void ClearLoadError();
}

/// <summary>
///     双视图 ViewModel（列表页 + 详情页复用同一实例）的详情子页加载失败状态，避免详情页错误串扰列表页。
/// </summary>
public interface IDetailLoadErrorState : INotifyPropertyChanged
{
    bool HasDetailLoadError { get; }
    string DetailLoadErrorTitle { get; }
    string DetailLoadErrorMessage { get; }
    void ClearDetailLoadError();
}
