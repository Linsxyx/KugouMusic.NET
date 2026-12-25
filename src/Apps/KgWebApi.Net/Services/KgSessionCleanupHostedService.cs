using KgWebApi.Net.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace KgWebApi.Net.Services;

public sealed class KgSessionCleanupHostedService(
    IServiceScopeFactory scopeFactory,
    IOptions<KgWebSessionOptions> sessionOptions,
    TimeProvider timeProvider,
    ILogger<KgSessionCleanupHostedService> logger) : BackgroundService
{
    private const int DeleteBatchSize = 200;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RunCleanupPassSafeAsync(stoppingToken);

        var interval = sessionOptions.Value.GetCleanupInterval();
        using var timer = new PeriodicTimer(interval, timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await RunCleanupPassSafeAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Graceful shutdown.
        }
    }

    public async Task<int> PurgeExpiredSessionsAsync(CancellationToken cancellationToken = default)
    {
        var ttl = sessionOptions.Value.GetTtl();
        var cutoffUtc = timeProvider.GetUtcNow() - ttl;

        using var scope = scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<KgWebApiDbContext>();

        // EF Core SQLite cannot translate DateTimeOffset relational comparisons directly;
        // project minimal columns and filter in memory to stay 100% compatible with existing DB rows.
        var candidates = await dbContext.Sessions
            .AsNoTracking()
            .Select(x => new { x.SessionKey, x.UpdatedAtUtc })
            .ToListAsync(cancellationToken);

        var expiredKeys = candidates
            .Where(x => x.UpdatedAtUtc < cutoffUtc)
            .Select(x => x.SessionKey)
            .ToList();

        if (expiredKeys.Count == 0)
            return 0;

        var totalDeleted = 0;
        for (var i = 0; i < expiredKeys.Count; i += DeleteBatchSize)
        {
            var batch = expiredKeys.GetRange(i, Math.Min(DeleteBatchSize, expiredKeys.Count - i));
            totalDeleted += await dbContext.Sessions
                .Where(x => batch.Contains(x.SessionKey))
                .ExecuteDeleteAsync(cancellationToken);
        }

        if (totalDeleted > 0)
        {
            logger.LogInformation(
                "Purged {DeletedCount} expired session(s) older than {CutoffUtc:O}.",
                totalDeleted,
                cutoffUtc);
        }

        return totalDeleted;
    }

    private async Task RunCleanupPassSafeAsync(CancellationToken stoppingToken)
    {
        try
        {
            await PurgeExpiredSessionsAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Graceful shutdown.
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error while purging expired KgSessions.");
        }
    }
}
