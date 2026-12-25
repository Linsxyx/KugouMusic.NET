using System.Text.Json;
using KgWebApi.Net;
using KgWebApi.Net.Data;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Transport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace KgWebApi.Tests;

internal sealed class FakeKgTransport(Func<KgRequest, JsonElement>? handler = null) : IKgTransport
{
    public List<KgRequest> RecordedRequests { get; } = [];

    public Task<JsonElement> SendAsync(KgRequest request)
    {
        RecordedRequests.Add(request);
        if (handler is not null)
            return Task.FromResult(handler(request));

        using var doc = JsonDocument.Parse("""{"status":1,"error_code":0,"data":{}}""");
        return Task.FromResult(doc.RootElement.Clone());
    }

    public Task<byte[]> SendBytesAsync(KgRequest request)
    {
        RecordedRequests.Add(request);
        if (handler is not null)
        {
            var json = handler(request).GetRawText();
            return Task.FromResult(System.Text.Encoding.UTF8.GetBytes(json));
        }

        return Task.FromResult(System.Text.Encoding.UTF8.GetBytes("""{"status":1,"error_code":0,"data":{}}"""));
    }
}

internal sealed class TestWebApiHost : IAsyncDisposable
{
    private readonly WebApplication _app;

    private TestWebApiHost(
        WebApplication app,
        HttpClient client,
        string tempRoot,
        string dbPath,
        string keyDirectory,
        FakeKgTransport transport)
    {
        _app = app;
        Client = client;
        TempRoot = tempRoot;
        DbPath = dbPath;
        KeyDirectory = keyDirectory;
        Transport = transport;
    }

    public HttpClient Client { get; }
    public IServiceProvider Services => _app.Services;
    public string TempRoot { get; }
    public string DbPath { get; }
    public string KeyDirectory { get; }
    public FakeKgTransport Transport { get; }

    public static async Task<TestWebApiHost> StartAsync(
        Dictionary<string, string?>? configOverrides = null,
        Func<KgRequest, JsonElement>? transportHandler = null)
    {
        var tempRoot = Path.Combine(
            Path.GetTempPath(),
            "kgwebapi-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        var dbPath = Path.Combine(tempRoot, "kgwebapi.test.db");
        var keyDirectory = Path.Combine(tempRoot, "dp-keys");
        var transport = new FakeKgTransport(transportHandler);

        var configValues = new Dictionary<string, string?>
        {
            ["ConnectionStrings:KgWebApi"] = $"Data Source={dbPath}",
            ["DataProtection:KeyDirectory"] = keyDirectory,
            ["Session:TtlDays"] = "30",
            ["Session:CleanupIntervalHours"] = "6",
            ["RateLimiting:GlobalPermitLimit"] = "300",
            ["RateLimiting:GlobalWindowSeconds"] = "60",
            ["RateLimiting:AuthStrictPermitLimit"] = "10",
            ["RateLimiting:AuthStrictWindowSeconds"] = "60",
            ["RateLimiting:HeavyIoPermitLimit"] = "20",
            ["RateLimiting:HeavyIoWindowSeconds"] = "60"
        };

        if (configOverrides is not null)
        {
            foreach (var (key, value) in configOverrides)
                configValues[key] = value;
        }

        var app = Program.BuildApplication(
            configurePreServices: builder =>
            {
                builder.WebHost.UseUrls("http://127.0.0.1:0");
                builder.Logging.ClearProviders();
                builder.Configuration.AddInMemoryCollection(configValues);
            },
            configurePostServices: builder =>
            {
                builder.Services.RemoveAll<IKgTransport>();
                builder.Services.AddSingleton<IKgTransport>(transport);
            },
            configureSerilog: false);

        await app.StartAsync();

        var baseAddress = new Uri(app.Urls.First());
        var handler = new HttpClientHandler
        {
            UseCookies = false,
            AllowAutoRedirect = false
        };
        var client = new HttpClient(handler)
        {
            BaseAddress = baseAddress
        };

        return new TestWebApiHost(app, client, tempRoot, dbPath, keyDirectory, transport);
    }

    public async Task WithDbContextAsync(Func<KgWebApiDbContext, Task> action)
    {
        using var scope = _app.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<KgWebApiDbContext>();
        await action(dbContext);
    }

    public async Task<T> WithDbContextAsync<T>(Func<KgWebApiDbContext, Task<T>> action)
    {
        using var scope = _app.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<KgWebApiDbContext>();
        return await action(dbContext);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();

        try
        {
            if (Directory.Exists(TempRoot))
                Directory.Delete(TempRoot, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }
}
