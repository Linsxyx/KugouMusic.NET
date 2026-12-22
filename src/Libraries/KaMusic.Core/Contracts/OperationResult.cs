namespace KaMusic.Core.Contracts;

/// <summary>
///     统一的业务操作反馈级别（取代在核心业务层直接引用 Avalonia NotificationType）。
/// </summary>
public enum OperationSeverity
{
    Info,
    Success,
    Warning,
    Error
}

/// <summary>
///     核心业务操作结构化反馈：由核心层产出，交由宿主 UI（桌面 Toast / 移动端提示 / CLI 状态栏）决定如何展示。
/// </summary>
public sealed record OperationFeedback(
    OperationSeverity Severity,
    string Title,
    string Message);

public readonly record struct OperationResult(
    bool Succeeded,
    string? ErrorCode = null,
    string? Message = null,
    OperationSeverity Severity = OperationSeverity.Info)
{
    public static OperationResult Ok(string? message = null) =>
        new(true, null, message, OperationSeverity.Success);

    public static OperationResult Fail(
        string errorCode,
        string message,
        OperationSeverity severity = OperationSeverity.Warning) =>
        new(false, errorCode, message, severity);
}

public readonly record struct OperationResult<T>(
    bool Succeeded,
    T? Value = default,
    string? ErrorCode = null,
    string? Message = null,
    OperationSeverity Severity = OperationSeverity.Info)
{
    public static OperationResult<T> Ok(T value, string? message = null) =>
        new(true, value, null, message, OperationSeverity.Success);

    public static OperationResult<T> Fail(
        string errorCode,
        string message,
        OperationSeverity severity = OperationSeverity.Warning) =>
        new(false, default, errorCode, message, severity);
}
