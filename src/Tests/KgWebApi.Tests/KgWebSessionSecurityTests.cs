using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using KgWebApi.Net.Controllers;
using KgWebApi.Net.Controllers.MobileApp;
using KgWebApi.Net.Data;
using KgWebApi.Net.Data.Entities;
using KgWebApi.Net.Models;
using KgWebApi.Net.Services;
using KuGou.Net.Protocol.Session;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace KgWebApi.Tests;

public sealed partial class KgWebSessionSecurityTests
{
    private static readonly Regex ValidSessionIdRegex = CreateValidSessionIdRegex();

    [GeneratedRegex("^[A-Za-z0-9._-]+$")]
    private static partial Regex CreateValidSessionIdRegex();

    private static void AssertValidCsprngSessionId(string? sessionId)
    {
        Assert.False(string.IsNullOrWhiteSpace(sessionId));
        Assert.Equal(43, sessionId!.Length);
        Assert.Matches(ValidSessionIdRegex, sessionId);
    }

    [Fact]
    public async Task UnknownOrAttackerSessionId_IsRejectedForPersistence_AndReplacedWithCsprngKey()
    {
        await using var host = await TestWebApiHost.StartAsync(transportHandler: req =>
        {
            var path = req.Path ?? string.Empty;
            var baseUrl = req.BaseUrl ?? string.Empty;
            if (path.Contains("register", StringComparison.OrdinalIgnoreCase) ||
                baseUrl.Contains("userservice", StringComparison.OrdinalIgnoreCase))
            {
                return JsonDocument.Parse("""{"status":1,"data":{"dfid":"server-dfid-1234567890"}}""").RootElement.Clone();
            }

            return JsonDocument.Parse("""{"status":1,"data":{}}""").RootElement.Clone();
        });

        // Also seed a forbidden legacy "default" row to ensure it can never be adopted.
        await host.WithDbContextAsync(async db =>
        {
            db.Sessions.Add(new KgSessionEntity
            {
                SessionKey = "default",
                UserId = "999999",
                Token = "legacy-default-token",
                VipType = "1",
                VipToken = "legacy-vip",
                Dfid = "legacy-dfid",
                Mid = "legacy-mid",
                Uuid = "legacy-uuid",
                InstallDev = "dev",
                InstallMac = "mac",
                InstallGuid = "guid",
                UpdatedAtUtc = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        });

        const string attackerKey = "attacker-fixed-session-id-12345";
        using var request = new HttpRequestMessage(HttpMethod.Get, "/register/dev");
        request.Headers.Add(KgWebSessionDefaults.HeaderName, attackerKey);

        using var response = await host.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var emittedKey = response.Headers.GetValues(KgWebSessionDefaults.HeaderName).Single();
        Assert.NotEqual(attackerKey, emittedKey);
        AssertValidCsprngSessionId(emittedKey);

        // Verify Set-Cookie emits the minted CSPRNG key as HttpOnly cookie.
        var setCookie = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        Assert.Contains($"{KgWebSessionDefaults.CookieName}={emittedKey}", setCookie, StringComparison.Ordinal);
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);

        // Verify attacker key was NEVER persisted, while server-minted key holds the registered dfid.
        await host.WithDbContextAsync(async db =>
        {
            Assert.Null(await db.Sessions.FindAsync(attackerKey));
            var persisted = await db.Sessions.FindAsync(emittedKey);
            Assert.NotNull(persisted);
            Assert.Equal("server-dfid-1234567890", persisted!.Dfid);
        });

        // Verify "default" is rejected even when present in DB.
        using var defaultReq = new HttpRequestMessage(HttpMethod.Get, "/mobile/app/versions");
        defaultReq.Headers.Add(KgWebSessionDefaults.HeaderName, "default");
        using var defaultResp = await host.Client.SendAsync(defaultReq);
        Assert.Equal(HttpStatusCode.OK, defaultResp.StatusCode);

        var defaultEmitted = defaultResp.Headers.GetValues(KgWebSessionDefaults.HeaderName).Single();
        Assert.NotEqual("default", defaultEmitted);
        AssertValidCsprngSessionId(defaultEmitted);
    }

    [Fact]
    public async Task AnonymousReadOnlyRequests_DoNotCreateKgSessionsRows()
    {
        await using var host = await TestWebApiHost.StartAsync(transportHandler: _ =>
            JsonDocument.Parse("""{"status":1,"errcode":0,"data":{"info":[]}}""").RootElement.Clone());

        await host.WithDbContextAsync(async db =>
        {
            db.AppVersions.Add(new AppVersionEntity
            {
                Platform = "Android",
                VersionName = "2.1.0",
                VersionCode = 210,
                UpdateContent = "Stability updates",
                DownloadUrl = "https://example.com/app-2.1.0.apk",
                ForceUpdate = false,
                ReleaseDate = new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero),
                CreatedAtUtc = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        });

        // 1. Anonymous GET /mobile/app/versions/latest with no session header.
        using var resp1 = await host.Client.GetAsync("/mobile/app/versions/latest?platform=Android");
        Assert.Equal(HttpStatusCode.OK, resp1.StatusCode);
        var sid1 = resp1.Headers.GetValues(KgWebSessionDefaults.HeaderName).Single();
        AssertValidCsprngSessionId(sid1);

        // 2. Anonymous GET /mobile/app/versions/latest with attacker-chosen session header.
        using var req2 = new HttpRequestMessage(HttpMethod.Get, "/mobile/app/versions/latest?platform=Android");
        req2.Headers.Add(KgWebSessionDefaults.HeaderName, "untrusted-anon-key");
        using var resp2 = await host.Client.SendAsync(req2);
        Assert.Equal(HttpStatusCode.OK, resp2.StatusCode);
        var sid2 = resp2.Headers.GetValues(KgWebSessionDefaults.HeaderName).Single();
        Assert.NotEqual("untrusted-anon-key", sid2);
        AssertValidCsprngSessionId(sid2);

        // 3. Anonymous GET /rank/list (resolves KuGouClient -> KgSessionManager) also does not persist empty rows.
        using var resp3 = await host.Client.GetAsync("/rank/list");
        Assert.Equal(HttpStatusCode.OK, resp3.StatusCode);

        var sessionCount = await host.WithDbContextAsync(db => db.Sessions.CountAsync());
        Assert.Equal(0, sessionCount);
    }

    [Fact]
    public async Task Legacy32HexPlaintextSession_LoadsTransparently_AndUpgradesToDpV1CiphertextOnSave()
    {
        await using var host = await TestWebApiHost.StartAsync(transportHandler: _ =>
            JsonDocument.Parse("""{"status":1,"errcode":0,"data":{"nickname":"LegacyUser"}}""").RootElement.Clone());

        const string legacySessionKey = "0123456789abcdef0123456789abcdef";
        const string plainToken = "legacy-kugou-token-abcdef";
        const string plainVipToken = "legacy-vip-token-987654";
        const string plainT1 = "legacy-t1-secret-value";

        await host.WithDbContextAsync(async db =>
        {
            db.Sessions.Add(new KgSessionEntity
            {
                SessionKey = legacySessionKey,
                UserId = "424242",
                Token = plainToken,
                VipType = "6",
                VipToken = plainVipToken,
                Dfid = "legacy-dfid-xyz",
                Mid = "01234567890123456789012345678901",
                Uuid = "legacy-uuid-xyz",
                InstallDev = "LEGACYDEV",
                InstallMac = "LEGACYMAC",
                InstallGuid = "LEGACYGUID",
                T1 = plainT1,
                UpdatedAtUtc = DateTimeOffset.UtcNow.AddDays(-5)
            });
            await db.SaveChangesAsync();
        });

        // Issue a request as the legacy kgka_Music_hl user.
        using var request = new HttpRequestMessage(HttpMethod.Get, "/user/detail");
        request.Headers.Add(KgWebSessionDefaults.HeaderName, legacySessionKey);
        using var response = await host.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        // Existing legacy 32-hex key is preserved seamlessly (zero downtime).
        var echoedKey = response.Headers.GetValues(KgWebSessionDefaults.HeaderName).Single();
        Assert.Equal(legacySessionKey, echoedKey);

        // Verify stored DB values were transparently upgraded to dp:v1: ciphertext.
        await host.WithDbContextAsync(async db =>
        {
            var entity = await db.Sessions.AsNoTracking().SingleAsync(x => x.SessionKey == legacySessionKey);
            Assert.StartsWith(KgWebSessionPersistence.ProtectedValuePrefix, entity.Token, StringComparison.Ordinal);
            Assert.StartsWith(KgWebSessionPersistence.ProtectedValuePrefix, entity.VipToken, StringComparison.Ordinal);
            Assert.NotNull(entity.T1);
            Assert.StartsWith(KgWebSessionPersistence.ProtectedValuePrefix, entity.T1!, StringComparison.Ordinal);

            Assert.DoesNotContain(plainToken, entity.Token, StringComparison.Ordinal);
            Assert.DoesNotContain(plainVipToken, entity.VipToken, StringComparison.Ordinal);
            Assert.DoesNotContain(plainT1, entity.T1!, StringComparison.Ordinal);
        });

        // Verify DataProtection persisted its key ring to the configured key directory.
        Assert.True(Directory.Exists(host.KeyDirectory));
        Assert.NotEmpty(Directory.GetFiles(host.KeyDirectory, "key-*.xml"));

        // Verify a fresh DI scope decrypts dp:v1: ciphertext back to exact original plaintext.
        using var scope = host.Services.CreateScope();
        var ctx = scope.ServiceProvider.GetRequiredService<IKgWebSessionContext>();
        ctx.SessionKey = legacySessionKey;
        var persistence = scope.ServiceProvider.GetRequiredService<ISessionPersistence>();
        var loaded = persistence.Load();

        Assert.NotNull(loaded);
        Assert.Equal("424242", loaded!.UserId);
        Assert.Equal(plainToken, loaded.Token);
        Assert.Equal(plainVipToken, loaded.VipToken);
        Assert.Equal(plainT1, loaded.T1);
        Assert.Equal("legacy-dfid-xyz", loaded.Dfid);
    }

    [Fact]
    public async Task LoginByMobile_RotatesSessionKeyOnSuccess_AndPreservesKeyOnUserSelection()
    {
        var returnUserSelection = true;

        await using var host = await TestWebApiHost.StartAsync(transportHandler: req =>
        {
            if (req.Path.Contains("login_by_verifycode", StringComparison.OrdinalIgnoreCase))
            {
                if (returnUserSelection)
                {
                    return JsonDocument.Parse(
                        """
                        {
                          "status": 0,
                          "error_code": 34175,
                          "data": {
                            "info_list": [
                              { "userid": 1001, "nickname": "AccountA", "appid": 3116, "username": "userA" },
                              { "userid": 1002, "nickname": "AccountB", "appid": 3116, "username": "userB" }
                            ]
                          }
                        }
                        """).RootElement.Clone();
                }

                return JsonDocument.Parse(
                    """
                    {
                      "status": 1,
                      "error_code": 0,
                      "data": {
                        "userid": 1001,
                        "token": "rotated-mobile-token-secret",
                        "t1": "rotated-mobile-t1-secret"
                      }
                    }
                    """).RootElement.Clone();
            }

            return JsonDocument.Parse("""{"status":1,"data":{}}""").RootElement.Clone();
        });

        const string preAuthKey = "preauth0123456789abcdef012345678";
        await host.WithDbContextAsync(async db =>
        {
            db.Sessions.Add(new KgSessionEntity
            {
                SessionKey = preAuthKey,
                UserId = "0",
                Token = "",
                VipType = "0",
                VipToken = "",
                Dfid = "preauth-dfid-001",
                Mid = "01234567890123456789012345678901",
                Uuid = "preauth-uuid-001",
                InstallDev = "DEV001",
                InstallMac = "MAC001",
                InstallGuid = "GUID001",
                UpdatedAtUtc = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        });

        // Step 1: RequiresUserSelection -> must NOT rotate session key.
        using var selectReq = new HttpRequestMessage(HttpMethod.Post, "/login/cellphone")
        {
            Content = JsonContent.Create(new { mobile = "13800138000", code = "123456" })
        };
        selectReq.Headers.Add(KgWebSessionDefaults.HeaderName, preAuthKey);

        using var selectResp = await host.Client.SendAsync(selectReq);
        Assert.Equal(HttpStatusCode.OK, selectResp.StatusCode);
        Assert.Equal(preAuthKey, selectResp.Headers.GetValues(KgWebSessionDefaults.HeaderName).Single());

        var selectionPayload = await selectResp.Content.ReadFromJsonAsync<MobileLoginAccountSelectionResponse>();
        Assert.NotNull(selectionPayload);
        Assert.True(selectionPayload!.RequiresUserSelection);
        Assert.Equal(2, selectionPayload.Accounts.Count);

        // Step 2: Final login with selected userId -> MUST rotate session key, delete old row, encrypt new row.
        returnUserSelection = false;
        using var loginReq = new HttpRequestMessage(HttpMethod.Post, "/login/cellphone")
        {
            Content = JsonContent.Create(new { mobile = "13800138000", code = "123456", userId = 1001L })
        };
        loginReq.Headers.Add(KgWebSessionDefaults.HeaderName, preAuthKey);

        using var loginResp = await host.Client.SendAsync(loginReq);
        Assert.Equal(HttpStatusCode.OK, loginResp.StatusCode);

        var rotatedKey = loginResp.Headers.GetValues(KgWebSessionDefaults.HeaderName).Single();
        Assert.NotEqual(preAuthKey, rotatedKey);
        AssertValidCsprngSessionId(rotatedKey);

        var setCookie = Assert.Single(loginResp.Headers.GetValues("Set-Cookie"));
        Assert.Contains($"{KgWebSessionDefaults.CookieName}={rotatedKey}", setCookie, StringComparison.Ordinal);

        await host.WithDbContextAsync(async db =>
        {
            Assert.Null(await db.Sessions.AsNoTracking().FirstOrDefaultAsync(x => x.SessionKey == preAuthKey));

            var rotatedEntity = await db.Sessions.AsNoTracking().SingleAsync(x => x.SessionKey == rotatedKey);
            Assert.Equal("1001", rotatedEntity.UserId);
            Assert.Equal("preauth-dfid-001", rotatedEntity.Dfid);
            Assert.StartsWith(KgWebSessionPersistence.ProtectedValuePrefix, rotatedEntity.Token, StringComparison.Ordinal);
            Assert.StartsWith(KgWebSessionPersistence.ProtectedValuePrefix, rotatedEntity.T1!, StringComparison.Ordinal);
        });

        // Verify decrypted values via persistence.
        using var scope = host.Services.CreateScope();
        var ctx = scope.ServiceProvider.GetRequiredService<IKgWebSessionContext>();
        ctx.SessionKey = rotatedKey;
        var loaded = scope.ServiceProvider.GetRequiredService<ISessionPersistence>().Load();
        Assert.NotNull(loaded);
        Assert.Equal("1001", loaded!.UserId);
        Assert.Equal("rotated-mobile-token-secret", loaded.Token);
        Assert.Equal("rotated-mobile-t1-secret", loaded.T1);
    }

    [Fact]
    public async Task CheckQrCode_RotatesSessionKeyOnLoginSuccess_AndLogOutInvalidatesSession()
    {
        var qrStatus = 1; // 1 = WaitingForScan, 4 = Success

        await using var host = await TestWebApiHost.StartAsync(transportHandler: req =>
        {
            if (req.Path.Contains("get_userinfo_qrcode", StringComparison.OrdinalIgnoreCase))
            {
                return qrStatus == 4
                    ? JsonDocument.Parse(
                        """
                        {
                          "status": 1,
                          "error_code": 0,
                          "data": {
                            "status": 4,
                            "userid": 556677,
                            "nickname": "QrUser",
                            "token": "qr-secret-token-7788"
                          }
                        }
                        """).RootElement.Clone()
                    : JsonDocument.Parse(
                        """
                        {
                          "status": 1,
                          "error_code": 0,
                          "data": {
                            "status": 1
                          }
                        }
                        """).RootElement.Clone();
            }

            return JsonDocument.Parse("""{"status":1,"data":{}}""").RootElement.Clone();
        });

        const string qrPreAuthKey = "qrpreauth1234567890abcdef1234567";
        await host.WithDbContextAsync(async db =>
        {
            db.Sessions.Add(new KgSessionEntity
            {
                SessionKey = qrPreAuthKey,
                UserId = "0",
                Token = "",
                VipType = "0",
                VipToken = "",
                Dfid = "qr-dfid",
                Mid = "01234567890123456789012345678901",
                Uuid = "qr-uuid",
                InstallDev = "QRDEV",
                InstallMac = "QRMAC",
                InstallGuid = "QRGUID",
                UpdatedAtUtc = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        });

        // WaitingForScan does NOT rotate.
        using var pollReq = new HttpRequestMessage(HttpMethod.Get, "/login/qr/check?key=test-qr-key");
        pollReq.Headers.Add(KgWebSessionDefaults.HeaderName, qrPreAuthKey);
        using var pollResp = await host.Client.SendAsync(pollReq);
        Assert.Equal(HttpStatusCode.OK, pollResp.StatusCode);
        Assert.Equal(qrPreAuthKey, pollResp.Headers.GetValues(KgWebSessionDefaults.HeaderName).Single());

        // Success (status == 4) DOES rotate and deletes old key.
        qrStatus = 4;
        using var successReq = new HttpRequestMessage(HttpMethod.Get, "/login/qr/check?key=test-qr-key");
        successReq.Headers.Add(KgWebSessionDefaults.HeaderName, qrPreAuthKey);
        using var successResp = await host.Client.SendAsync(successReq);
        Assert.Equal(HttpStatusCode.OK, successResp.StatusCode);

        var rotatedKey = successResp.Headers.GetValues(KgWebSessionDefaults.HeaderName).Single();
        Assert.NotEqual(qrPreAuthKey, rotatedKey);
        AssertValidCsprngSessionId(rotatedKey);

        await host.WithDbContextAsync(async db =>
        {
            Assert.Null(await db.Sessions.FindAsync(qrPreAuthKey));
            var entity = await db.Sessions.FindAsync(rotatedKey);
            Assert.NotNull(entity);
            Assert.Equal("556677", entity!.UserId);
            Assert.StartsWith(KgWebSessionPersistence.ProtectedValuePrefix, entity.Token, StringComparison.Ordinal);
        });

        // POST /login/logout deletes the session row without creating a zombie row and emits a fresh key.
        using var logoutReq = new HttpRequestMessage(HttpMethod.Post, "/login/logout");
        logoutReq.Headers.Add(KgWebSessionDefaults.HeaderName, rotatedKey);
        using var logoutResp = await host.Client.SendAsync(logoutReq);
        Assert.Equal(HttpStatusCode.OK, logoutResp.StatusCode);

        var postLogoutKey = logoutResp.Headers.GetValues(KgWebSessionDefaults.HeaderName).Single();
        Assert.NotEqual(rotatedKey, postLogoutKey);
        AssertValidCsprngSessionId(postLogoutKey);

        var remainingRows = await host.WithDbContextAsync(db => db.Sessions.CountAsync());
        Assert.Equal(0, remainingRows);
    }

    [Fact]
    public async Task ExpiredSession_IsRejectedByMiddlewareAndPersistence_AndPurgedByCleanupService()
    {
        await using var host = await TestWebApiHost.StartAsync(new Dictionary<string, string?>
        {
            ["Session:TtlDays"] = "30"
        });

        const string expiredKey = "expired0123456789abcdef012345678";
        const string activeKey = "active00123456789abcdef012345678";

        await host.WithDbContextAsync(async db =>
        {
            db.Sessions.AddRange(
                new KgSessionEntity
                {
                    SessionKey = expiredKey,
                    UserId = "111",
                    Token = "old-token",
                    VipType = "0",
                    VipToken = "",
                    Dfid = "dfid-old",
                    Mid = "mid-old",
                    Uuid = "uuid-old",
                    InstallDev = "dev",
                    InstallMac = "mac",
                    InstallGuid = "guid",
                    UpdatedAtUtc = DateTimeOffset.UtcNow.AddDays(-31)
                },
                new KgSessionEntity
                {
                    SessionKey = activeKey,
                    UserId = "222",
                    Token = "fresh-token",
                    VipType = "0",
                    VipToken = "",
                    Dfid = "dfid-fresh",
                    Mid = "mid-fresh",
                    Uuid = "uuid-fresh",
                    InstallDev = "dev",
                    InstallMac = "mac",
                    InstallGuid = "guid",
                    UpdatedAtUtc = DateTimeOffset.UtcNow.AddDays(-1)
                });
            await db.SaveChangesAsync();
        });

        // Middleware rejects expired key and mints a fresh CSPRNG key.
        using var expiredReq = new HttpRequestMessage(HttpMethod.Get, "/mobile/app/versions");
        expiredReq.Headers.Add(KgWebSessionDefaults.HeaderName, expiredKey);
        using var expiredResp = await host.Client.SendAsync(expiredReq);
        Assert.Equal(HttpStatusCode.OK, expiredResp.StatusCode);

        var emittedKey = expiredResp.Headers.GetValues(KgWebSessionDefaults.HeaderName).Single();
        Assert.NotEqual(expiredKey, emittedKey);
        AssertValidCsprngSessionId(emittedKey);

        // Persistence also refuses to load an expired row directly.
        using (var scope = host.Services.CreateScope())
        {
            var ctx = scope.ServiceProvider.GetRequiredService<IKgWebSessionContext>();
            ctx.SessionKey = expiredKey;
            var loaded = scope.ServiceProvider.GetRequiredService<ISessionPersistence>().Load();
            Assert.Null(loaded);
        }

        // Cleanup service purges expired row and preserves active row.
        var cleanupService = host.Services.GetRequiredService<KgSessionCleanupHostedService>();
        var purgedCount = await cleanupService.PurgeExpiredSessionsAsync();
        Assert.Equal(1, purgedCount);

        await host.WithDbContextAsync(async db =>
        {
            Assert.Null(await db.Sessions.AsNoTracking().FirstOrDefaultAsync(x => x.SessionKey == expiredKey));
            Assert.NotNull(await db.Sessions.AsNoTracking().FirstOrDefaultAsync(x => x.SessionKey == activeKey));
        });
    }

    [Fact]
    public async Task RateLimiter_Returns429JsonOnBurstAboveConfiguredLimits()
    {
        await using var host = await TestWebApiHost.StartAsync(
            configOverrides: new Dictionary<string, string?>
            {
                ["RateLimiting:GlobalPermitLimit"] = "3",
                ["RateLimiting:GlobalWindowSeconds"] = "60",
                ["RateLimiting:AuthStrictPermitLimit"] = "2",
                ["RateLimiting:AuthStrictWindowSeconds"] = "60",
                ["RateLimiting:HeavyIoPermitLimit"] = "2",
                ["RateLimiting:HeavyIoWindowSeconds"] = "60"
            },
            transportHandler: _ => JsonDocument.Parse("""{"status":1,"data":{}}""").RootElement.Clone());

        // 1. Global limiter: 3 allowed, 4th returns 429 JSON for IP 203.0.113.10.
        for (var i = 0; i < 3; i++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "/mobile/app/versions");
            req.Headers.Add("X-Forwarded-For", "203.0.113.10");
            using var resp = await host.Client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }

        using (var throttledReq = new HttpRequestMessage(HttpMethod.Get, "/mobile/app/versions"))
        {
            throttledReq.Headers.Add("X-Forwarded-For", "203.0.113.10");
            using var throttledResp = await host.Client.SendAsync(throttledReq);
            Assert.Equal(HttpStatusCode.TooManyRequests, throttledResp.StatusCode);

            var err = await throttledResp.Content.ReadFromJsonAsync<ApiErrorResponse>();
            Assert.NotNull(err);
            Assert.Equal(0, err!.Status);
            Assert.Equal(42900, err.ErrorCode);
            Assert.False(string.IsNullOrWhiteSpace(err.Msg));
        }

        // 2. auth-strict policy on /captcha/sent: 2 allowed, 3rd returns 429 JSON for IP 203.0.113.20.
        for (var i = 0; i < 2; i++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/captcha/sent?mobile=13800138000");
            req.Headers.Add("X-Forwarded-For", "203.0.113.20");
            using var resp = await host.Client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }

        using (var authThrottled = new HttpRequestMessage(HttpMethod.Post, "/captcha/sent?mobile=13800138000"))
        {
            authThrottled.Headers.Add("X-Forwarded-For", "203.0.113.20");
            using var resp = await host.Client.SendAsync(authThrottled);
            Assert.Equal(HttpStatusCode.TooManyRequests, resp.StatusCode);
        }

        // 3. heavy-io policy on /playlist/external/parse: 2 allowed (400 validation), 3rd returns 429 JSON for IP 203.0.113.30.
        for (var i = 0; i < 2; i++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/playlist/external/parse")
            {
                Content = JsonContent.Create(new { sourceText = "" })
            };
            req.Headers.Add("X-Forwarded-For", "203.0.113.30");
            using var resp = await host.Client.SendAsync(req);
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        }

        using (var heavyThrottled = new HttpRequestMessage(HttpMethod.Post, "/playlist/external/parse")
        {
            Content = JsonContent.Create(new { sourceText = "" })
        })
        {
            heavyThrottled.Headers.Add("X-Forwarded-For", "203.0.113.30");
            using var resp = await host.Client.SendAsync(heavyThrottled);
            Assert.Equal(HttpStatusCode.TooManyRequests, resp.StatusCode);
        }
    }

    [Fact]
    public async Task MobileAppVersionsContract_RemainsIntact()
    {
        await using var host = await TestWebApiHost.StartAsync();

        var v1Date = new DateTimeOffset(2026, 1, 15, 8, 0, 0, TimeSpan.Zero);
        var v2Date = new DateTimeOffset(2026, 4, 10, 12, 30, 0, TimeSpan.Zero);

        await host.WithDbContextAsync(async db =>
        {
            db.AppVersions.AddRange(
                new AppVersionEntity
                {
                    Platform = "Android",
                    VersionName = "1.0.0",
                    VersionCode = 100,
                    UpdateContent = "Initial release",
                    DownloadUrl = "https://cdn.example.com/android-1.0.0.apk",
                    ForceUpdate = false,
                    ReleaseDate = v1Date,
                    CreatedAtUtc = v1Date
                },
                new AppVersionEntity
                {
                    Platform = "Android",
                    VersionName = "1.2.0",
                    VersionCode = 120,
                    UpdateContent = "Security hardening",
                    DownloadUrl = "https://cdn.example.com/android-1.2.0.apk",
                    ForceUpdate = true,
                    ReleaseDate = v2Date,
                    CreatedAtUtc = v2Date
                },
                new AppVersionEntity
                {
                    Platform = "iOS",
                    VersionName = "1.1.0",
                    VersionCode = 110,
                    UpdateContent = "iOS release",
                    DownloadUrl = "https://cdn.example.com/ios-1.1.0.ipa",
                    ForceUpdate = false,
                    ReleaseDate = v1Date,
                    CreatedAtUtc = v1Date
                });
            await db.SaveChangesAsync();
        });

        // GET /mobile/app/versions/latest?platform=Android
        using var latestResp = await host.Client.GetAsync("/mobile/app/versions/latest?platform=Android");
        Assert.Equal(HttpStatusCode.OK, latestResp.StatusCode);

        var latestJson = await latestResp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(latestJson);
        var root = doc.RootElement;
        Assert.Equal("Android", root.GetProperty("platform").GetString());
        Assert.Equal("1.2.0", root.GetProperty("versionName").GetString());
        Assert.Equal(120, root.GetProperty("versionCode").GetInt32());
        Assert.Equal("Security hardening", root.GetProperty("updateContent").GetString());
        Assert.Equal("https://cdn.example.com/android-1.2.0.apk", root.GetProperty("downloadUrl").GetString());
        Assert.True(root.GetProperty("forceUpdate").GetBoolean());
        Assert.Equal(v2Date, root.GetProperty("releaseDate").GetDateTimeOffset());

        // GET /mobile/app/versions?platform=Android
        var versions = await host.Client.GetFromJsonAsync<List<AppVersionDto>>("/mobile/app/versions?platform=Android");
        Assert.NotNull(versions);
        Assert.Equal(2, versions!.Count);
        Assert.Equal([120, 100], versions.Select(v => v.VersionCode).ToArray());

        // Missing platform returns 404 ApiErrorResponse
        using var missingResp = await host.Client.GetAsync("/mobile/app/versions/latest?platform=Windows");
        Assert.Equal(HttpStatusCode.NotFound, missingResp.StatusCode);
        var missingError = await missingResp.Content.ReadFromJsonAsync<ApiErrorResponse>();
        Assert.NotNull(missingError);
        Assert.Equal(0, missingError!.Status);
        Assert.Equal(40400, missingError.ErrorCode);
    }

    [Fact]
    public async Task SqlitePragmas_AndAudioMatchSizeLimit_AreEnforced()
    {
        await using var host = await TestWebApiHost.StartAsync();

        // Verify SQLite WAL, synchronous=NORMAL (1), busy_timeout=5000 on live connections.
        await host.WithDbContextAsync(async db =>
        {
            await db.Database.OpenConnectionAsync();
            var conn = db.Database.GetDbConnection();

            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "PRAGMA journal_mode;";
                var journalMode = Convert.ToString(await cmd.ExecuteScalarAsync());
                Assert.Equal("wal", journalMode, StringComparer.OrdinalIgnoreCase);
            }

            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "PRAGMA synchronous;";
                var synchronous = Convert.ToInt32(await cmd.ExecuteScalarAsync());
                Assert.Equal(1, synchronous); // NORMAL
            }

            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "PRAGMA busy_timeout;";
                var busyTimeout = Convert.ToInt32(await cmd.ExecuteScalarAsync());
                Assert.Equal(5000, busyTimeout);
            }
        });

        // Verify POST /audio/match rejects payloads larger than 10MB with 413 Payload Too Large.
        // Use Expect: 100-continue so Kestrel's RequestSizeLimit rejects cleanly before socket body write.
        var oversizedPayload = new byte[SongController.MaxAudioMatchBytes + 1];
        using var audioRequest = new HttpRequestMessage(HttpMethod.Post, "/audio/match")
        {
            Content = new ByteArrayContent(oversizedPayload)
        };
        audioRequest.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        audioRequest.Headers.ExpectContinue = true;

        using var response = await host.Client.SendAsync(audioRequest);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);

        // Also verify controller's explicit length guard returns 413 ApiErrorResponse directly
        // even if invoked without Kestrel's request size limit filter.
        using var scope = host.Services.CreateScope();
        var songController = scope.ServiceProvider.GetRequiredService<SongController>();
        var httpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        httpContext.Request.ContentType = "application/octet-stream";
        httpContext.Request.ContentLength = SongController.MaxAudioMatchBytes + 1;
        httpContext.Request.Body = new MemoryStream(new byte[16]);
        songController.ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext
        {
            HttpContext = httpContext
        };

        var directResult = await songController.MatchAudio();
        var objectResult = Assert.IsType<Microsoft.AspNetCore.Mvc.ObjectResult>(directResult);
        Assert.Equal(Microsoft.AspNetCore.Http.StatusCodes.Status413PayloadTooLarge, objectResult.StatusCode);
        var errorPayload = Assert.IsType<ApiErrorResponse>(objectResult.Value);
        Assert.Equal(41301, errorPayload.ErrorCode);
    }

    [Fact]
    public async Task CorruptedProtectedSessionPayload_LogsErrorAndReturnsNullInsteadOfCrashing()
    {
        await using var host = await TestWebApiHost.StartAsync();

        const string corruptedKey = "corrupted1234567890abcdef1234567";
        await host.WithDbContextAsync(async db =>
        {
            db.Sessions.Add(new KgSessionEntity
            {
                SessionKey = corruptedKey,
                UserId = "777",
                Token = $"{KgWebSessionPersistence.ProtectedValuePrefix}not-valid-protected-payload",
                VipType = "0",
                VipToken = "",
                Dfid = "dfid-777",
                Mid = "mid-777",
                Uuid = "uuid-777",
                InstallDev = "dev",
                InstallMac = "mac",
                InstallGuid = "guid",
                UpdatedAtUtc = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        });

        using var scope = host.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<KgWebApiDbContext>();
        var dataProtection = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>();
        var options = scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<KgWebSessionOptions>>();
        var timeProvider = scope.ServiceProvider.GetRequiredService<TimeProvider>();
        var sessionContext = new KgWebSessionContext { SessionKey = corruptedKey };
        var captureLogger = new CapturingLogger<KgWebSessionPersistence>();

        var persistence = new KgWebSessionPersistence(
            dbContext,
            sessionContext,
            dataProtection,
            options,
            timeProvider,
            captureLogger);

        var loaded = persistence.Load();
        Assert.Null(loaded);
        Assert.Contains(captureLogger.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Error);
    }

    [Fact]
    public async Task ExistingSessionCookie_IsAccepted_AndEmptySessionContextNeverPersistsDefault()
    {
        await using var host = await TestWebApiHost.StartAsync();

        const string cookieKey = "cookie0123456789abcdef0123456789";
        await host.WithDbContextAsync(async db =>
        {
            db.Sessions.Add(new KgSessionEntity
            {
                SessionKey = cookieKey,
                UserId = "333",
                Token = "cookie-token",
                VipType = "0",
                VipToken = "",
                Dfid = "cookie-dfid",
                Mid = "cookie-mid",
                Uuid = "cookie-uuid",
                InstallDev = "dev",
                InstallMac = "mac",
                InstallGuid = "guid",
                UpdatedAtUtc = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        });

        using var cookieReq = new HttpRequestMessage(HttpMethod.Get, "/mobile/app/versions");
        cookieReq.Headers.Add("Cookie", $"{KgWebSessionDefaults.CookieName}={cookieKey}");
        using var cookieResp = await host.Client.SendAsync(cookieReq);
        Assert.Equal(HttpStatusCode.OK, cookieResp.StatusCode);
        Assert.Equal(cookieKey, cookieResp.Headers.GetValues(KgWebSessionDefaults.HeaderName).Single());

        // Without middleware binding a key, KgWebSessionPersistence must refuse to persist under "default".
        using var scope = host.Services.CreateScope();
        var persistence = scope.ServiceProvider.GetRequiredService<ISessionPersistence>();
        persistence.Save(new KgSession
        {
            UserId = "444",
            Token = "should-not-persist-under-default",
            Dfid = "some-dfid"
        });

        await host.WithDbContextAsync(async db =>
        {
            Assert.Null(await db.Sessions.FindAsync("default"));
            Assert.Equal(1, await db.Sessions.CountAsync());
        });
    }

    private sealed class CapturingLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
    {
        public List<(Microsoft.Extensions.Logging.LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, formatter(state, exception), exception));
        }
    }
}
