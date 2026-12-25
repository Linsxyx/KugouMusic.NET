using System.Text.RegularExpressions;
using KgWebApi.Net.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace KgWebApi.Net.Services;

public sealed partial class KgWebSessionMiddleware(RequestDelegate next)
{
    private static readonly Regex SessionKeyPattern = CreateSessionKeyPattern();

    public async Task InvokeAsync(
        HttpContext context,
        IKgWebSessionContext sessionContext,
        KgWebApiDbContext dbContext,
        IOptions<KgWebSessionOptions> sessionOptions,
        TimeProvider timeProvider)
    {
        var ttl = sessionOptions.Value.GetTtl();
        var nowUtc = timeProvider.GetUtcNow();
        var (sessionKey, isExisting) = await ResolveSessionKeyAsync(
            context,
            dbContext,
            nowUtc - ttl,
            context.RequestAborted);

        sessionContext.SessionKey = sessionKey;
        sessionContext.IsExistingSession = isExisting;

        context.Response.OnStarting(() =>
        {
            var effectiveKey = sessionContext.SessionKey;
            if (string.IsNullOrWhiteSpace(effectiveKey))
                return Task.CompletedTask;

            context.Response.Headers[KgWebSessionDefaults.HeaderName] = effectiveKey;
            context.Response.Cookies.Append(
                KgWebSessionDefaults.CookieName,
                effectiveKey,
                new CookieOptions
                {
                    HttpOnly = true,
                    IsEssential = true,
                    SameSite = SameSiteMode.Lax,
                    Secure = context.Request.IsHttps,
                    Expires = timeProvider.GetUtcNow().Add(ttl)
                });
            return Task.CompletedTask;
        });

        await next(context);
    }

    private static async Task<(string SessionKey, bool IsExisting)> ResolveSessionKeyAsync(
        HttpContext context,
        KgWebApiDbContext dbContext,
        DateTimeOffset cutoffUtc,
        CancellationToken cancellationToken)
    {
        var candidate = ExtractCandidateSessionKey(context);
        if (IsValidSessionKey(candidate))
        {
            var existing = await dbContext.Sessions
                .AsNoTracking()
                .Where(x => x.SessionKey == candidate)
                .Select(x => new { x.UpdatedAtUtc })
                .FirstOrDefaultAsync(cancellationToken);

            if (existing is not null && existing.UpdatedAtUtc >= cutoffUtc)
                return (candidate!, true);
        }

        // Never adopt or persist an unknown, expired, or attacker-chosen session ID.
        return (KgWebSessionKeyGenerator.Generate(), false);
    }

    private static string? ExtractCandidateSessionKey(HttpContext context)
    {
        var headerValue = context.Request.Headers[KgWebSessionDefaults.HeaderName].ToString();
        if (!string.IsNullOrEmpty(headerValue))
            return headerValue;

        if (context.Request.Cookies.TryGetValue(KgWebSessionDefaults.CookieName, out var cookieValue) &&
            !string.IsNullOrEmpty(cookieValue))
            return cookieValue;

        return null;
    }

    private static bool IsValidSessionKey(string? value)
    {
        return !string.IsNullOrWhiteSpace(value) &&
               value.Length <= 128 &&
               !KgWebSessionDefaults.IsForbiddenSessionKey(value) &&
               SessionKeyPattern.IsMatch(value);
    }

    [GeneratedRegex("^[A-Za-z0-9._-]+$")]
    private static partial Regex CreateSessionKeyPattern();
}
