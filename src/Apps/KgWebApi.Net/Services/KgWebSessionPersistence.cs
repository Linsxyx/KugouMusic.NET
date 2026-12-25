using System.Security.Cryptography;
using KgWebApi.Net.Data;
using KgWebApi.Net.Data.Entities;
using KuGou.Net.Protocol.Session;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

namespace KgWebApi.Net.Services;

public interface IKgWebSessionStore : ISessionPersistence
{
    string RotateSessionKey(KgSession session);
}

public sealed class KgWebSessionPersistence(
    KgWebApiDbContext dbContext,
    IKgWebSessionContext sessionContext,
    IDataProtectionProvider dataProtectionProvider,
    IOptions<KgWebSessionOptions> sessionOptions,
    TimeProvider timeProvider,
    ILogger<KgWebSessionPersistence> logger)
    : IKgWebSessionStore
{
    public const string DataProtectionPurpose = "KgWebApi.Sessions.v1";
    public const string ProtectedValuePrefix = "dp:v1:";

    private readonly IDataProtector _protector = dataProtectionProvider.CreateProtector(DataProtectionPurpose);

    public KgSession? Load()
    {
        if (!TryGetValidSessionKey(out var sessionKey))
            return null;

        try
        {
            var entity = dbContext.Sessions.Find(sessionKey);
            if (entity is null)
                return null;

            var cutoffUtc = timeProvider.GetUtcNow() - sessionOptions.Value.GetTtl();
            if (entity.UpdatedAtUtc < cutoffUtc)
            {
                logger.LogInformation(
                    "Ignoring expired session {SessionKey} last updated at {UpdatedAtUtc:O}.",
                    MaskSessionKey(sessionKey),
                    entity.UpdatedAtUtc);
                return null;
            }

            return ToSession(entity);
        }
        catch (CryptographicException ex)
        {
            logger.LogError(
                ex,
                "Failed to decrypt protected fields for session {SessionKey}.",
                MaskSessionKey(sessionKey));
            return null;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to load session {SessionKey} from database.",
                MaskSessionKey(sessionKey));
            return null;
        }
    }

    public void Save(KgSession session)
    {
        if (!TryGetValidSessionKey(out var sessionKey))
        {
            logger.LogWarning("Skipping session persistence because no valid session key is bound to the context.");
            return;
        }

        try
        {
            var entity = dbContext.Sessions.Find(sessionKey);

            // Prevent anonymous read-only requests (e.g., /rank/list or post-logout empty state)
            // from inserting unauthenticated, unregistered rows into SQLite.
            if (entity is null && !HasPersistableState(session))
                return;

            if (entity is null)
            {
                entity = new KgSessionEntity { SessionKey = sessionKey };
                dbContext.Sessions.Add(entity);
            }

            ApplySession(entity, session);
            entity.UpdatedAtUtc = timeProvider.GetUtcNow();
            dbContext.SaveChanges();
            sessionContext.IsExistingSession = true;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to persist session {SessionKey} to database.",
                MaskSessionKey(sessionKey));
        }
    }

    public void Clear()
    {
        if (!TryGetValidSessionKey(out var sessionKey))
            return;

        try
        {
            var entity = dbContext.Sessions.Find(sessionKey);
            if (entity is null)
                return;

            dbContext.Sessions.Remove(entity);
            dbContext.SaveChanges();
            sessionContext.IsExistingSession = false;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to clear session {SessionKey} from database.",
                MaskSessionKey(sessionKey));
        }
    }

    public string RotateSessionKey(KgSession session)
    {
        var oldKey = sessionContext.SessionKey;
        var newKey = KgWebSessionKeyGenerator.Generate();

        try
        {
            if (!string.IsNullOrWhiteSpace(oldKey) && !KgWebSessionDefaults.IsForbiddenSessionKey(oldKey))
            {
                var oldEntity = dbContext.Sessions.Find(oldKey);
                if (oldEntity is not null)
                    dbContext.Sessions.Remove(oldEntity);
            }

            var newEntity = new KgSessionEntity { SessionKey = newKey };
            ApplySession(newEntity, session);
            newEntity.UpdatedAtUtc = timeProvider.GetUtcNow();
            dbContext.Sessions.Add(newEntity);

            dbContext.SaveChanges();

            sessionContext.SessionKey = newKey;
            sessionContext.IsExistingSession = true;
            return newKey;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to rotate session key from {OldSessionKey} to {NewSessionKey}.",
                MaskSessionKey(oldKey),
                MaskSessionKey(newKey));
            throw;
        }
    }

    private KgSession ToSession(KgSessionEntity entity)
    {
        return new KgSession
        {
            UserId = entity.UserId,
            Token = UnprotectSecret(entity.Token),
            VipType = entity.VipType,
            VipToken = UnprotectSecret(entity.VipToken),
            Dfid = entity.Dfid,
            Mid = entity.Mid,
            Uuid = entity.Uuid,
            InstallDev = entity.InstallDev,
            InstallMac = entity.InstallMac,
            InstallGuid = entity.InstallGuid,
            T1 = UnprotectSecret(entity.T1)
        };
    }

    private void ApplySession(KgSessionEntity entity, KgSession session)
    {
        entity.UserId = session.UserId;
        entity.Token = ProtectSecret(session.Token);
        entity.VipType = session.VipType;
        entity.VipToken = ProtectSecret(session.VipToken);
        entity.Dfid = session.Dfid;
        entity.Mid = session.Mid;
        entity.Uuid = session.Uuid;
        entity.InstallDev = session.InstallDev;
        entity.InstallMac = session.InstallMac;
        entity.InstallGuid = session.InstallGuid;
        entity.T1 = string.IsNullOrWhiteSpace(session.T1) ? null : ProtectSecret(session.T1);
    }

    private string ProtectSecret(string? plainValue)
    {
        if (string.IsNullOrEmpty(plainValue))
            return string.Empty;

        if (plainValue.StartsWith(ProtectedValuePrefix, StringComparison.Ordinal))
            return plainValue;

        return ProtectedValuePrefix + _protector.Protect(plainValue);
    }

    private string UnprotectSecret(string? storedValue)
    {
        if (string.IsNullOrEmpty(storedValue))
            return string.Empty;

        if (!storedValue.StartsWith(ProtectedValuePrefix, StringComparison.Ordinal))
            return storedValue;

        var protectedPayload = storedValue[ProtectedValuePrefix.Length..];
        return _protector.Unprotect(protectedPayload);
    }

    private bool TryGetValidSessionKey(out string sessionKey)
    {
        var current = sessionContext.SessionKey;
        if (string.IsNullOrWhiteSpace(current) || KgWebSessionDefaults.IsForbiddenSessionKey(current))
        {
            sessionKey = string.Empty;
            return false;
        }

        sessionKey = current;
        return true;
    }

    private static bool HasPersistableState(KgSession session)
    {
        var hasUserId = !string.IsNullOrWhiteSpace(session.UserId) &&
                        !string.Equals(session.UserId, "0", StringComparison.Ordinal);
        var hasToken = !string.IsNullOrWhiteSpace(session.Token);
        var hasVipToken = !string.IsNullOrWhiteSpace(session.VipToken);
        var hasT1 = !string.IsNullOrWhiteSpace(session.T1);
        var hasRegisteredDfid = !string.IsNullOrWhiteSpace(session.Dfid) &&
                                !string.Equals(session.Dfid, "-", StringComparison.Ordinal);

        return hasUserId || hasToken || hasVipToken || hasT1 || hasRegisteredDfid;
    }

    private static string MaskSessionKey(string? sessionKey)
    {
        if (string.IsNullOrEmpty(sessionKey))
            return "<empty>";

        return sessionKey.Length <= 6 ? "***" : $"{sessionKey[..6]}***";
    }
}
