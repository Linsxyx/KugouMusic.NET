namespace KugouAvaloniaPlayer.Services;

public interface ISessionProtector
{
    string Protect(string json);
    string Unprotect(string content);
}

public sealed class PassThroughSessionProtector : ISessionProtector
{
    public string Protect(string json) => json;
    public string Unprotect(string content) => content;
}
