using System.Globalization;
using System.Net;
using System.Threading.RateLimiting;
using KgWebApi.Net.Data;
using KgWebApi.Net.Models;
using KgWebApi.Net.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.OpenApi;
using Scalar.AspNetCore;
using Serilog;
using Serilog.Events;

namespace KgWebApi.Net;

public partial class Program
{
    public static void Main(string[] args)
    {
        var app = BuildApplication(args, configureSerilog: true);

        try
        {
            app.Run();
        }
        finally
        {
            Log.CloseAndFlush();
        }
    }

    public static WebApplication BuildApplication(
        string[]? args = null,
        Action<WebApplicationBuilder>? configurePreServices = null,
        Action<WebApplicationBuilder>? configurePostServices = null,
        bool configureSerilog = false)
    {
        var builder = WebApplication.CreateBuilder(args ?? []);
        configurePreServices?.Invoke(builder);

        if (configureSerilog)
            ConfigureLogging(builder);

        ConfigureServices(builder);
        configurePostServices?.Invoke(builder);

        var app = builder.Build();
        InitializeDatabase(app);
        ConfigurePipeline(app, useSerilogRequestLogging: configureSerilog);
        return app;
    }

    private static void ConfigureLogging(WebApplicationBuilder builder)
    {
        var logDir = Path.Combine(builder.Environment.ContentRootPath, "Logs");

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
            .MinimumLevel.Override("Microsoft.EntityFrameworkCore.Database.Command", LogEventLevel.Warning)
            .MinimumLevel.Override("System.Net.Http.HttpClient", LogEventLevel.Warning)
            .MinimumLevel.Override("Microsoft.Extensions.Http", LogEventLevel.Warning)
            .Enrich.FromLogContext()
#if DEBUG
            .WriteTo.Async(a => a.Console(outputTemplate:
                "[{Timestamp:HH:mm:ss} {Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}"))
#else
            .WriteTo.Async(a => a.Console(outputTemplate:
                "[{Timestamp:HH:mm:ss} {Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}"))
            .WriteTo.Async(a => a.File(
                Path.Combine(logDir, "kgwebapi-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 30,
                retainedFileTimeLimit: TimeSpan.FromDays(30),
                fileSizeLimitBytes: 20 * 1024 * 1024,
                rollOnFileSizeLimit: true,
                shared: true,
                outputTemplate:
                "[{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} {Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}"))
#endif
            .CreateLogger();

        builder.Host.UseSerilog();
    }

    private static void ConfigureServices(WebApplicationBuilder builder)
    {
        builder.Services.Configure<KgWebSessionOptions>(
            builder.Configuration.GetSection(KgWebSessionOptions.SectionName));
        builder.Services.Configure<KgWebRateLimitOptions>(
            builder.Configuration.GetSection(KgWebRateLimitOptions.SectionName));
        builder.Services.Configure<KgWebReverseProxyOptions>(
            builder.Configuration.GetSection(KgWebReverseProxyOptions.SectionName));

        var configuredKeyDirectory = builder.Configuration["DataProtection:KeyDirectory"];
        var dataProtectionKeyDirectory = !string.IsNullOrWhiteSpace(configuredKeyDirectory)
            ? configuredKeyDirectory
            : Path.Combine(builder.Environment.ContentRootPath, "App_Data", "dataprotection-keys");
        Directory.CreateDirectory(dataProtectionKeyDirectory);

        builder.Services
            .AddDataProtection()
            .PersistKeysToFileSystem(new DirectoryInfo(dataProtectionKeyDirectory))
            .SetApplicationName("KgWebApi.Net");

        var configuredConnectionString = builder.Configuration.GetConnectionString("KgWebApi");
        var rawConnectionString = !string.IsNullOrWhiteSpace(configuredConnectionString)
            ? configuredConnectionString
            : $"Data Source={Path.Combine(builder.Environment.ContentRootPath, "App_Data", "kgwebapi.multisession.db")}";
        var sqliteConnectionString = NormalizeSqliteConnectionString(
            rawConnectionString,
            builder.Environment.ContentRootPath);

        var pragmaInterceptor = new SqlitePragmaConnectionInterceptor();
        builder.Services.AddDbContext<KgWebApiDbContext>(options =>
            options.UseSqlite(sqliteConnectionString)
                .AddInterceptors(pragmaInterceptor));

        builder.Services
            .AddControllers()
            .AddApplicationPart(typeof(Program).Assembly)
            .AddControllersAsServices();

        builder.Services.AddHttpClient(WebApiKgHttpClientNames.KuGou)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                UseCookies = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
                MaxConnectionsPerServer = 64
            })
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan);

        builder.Services.AddHttpContextAccessor();
        builder.Services.AddWebApiKuGouServices();

        builder.Services.AddSingleton<KgSessionCleanupHostedService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<KgSessionCleanupHostedService>());

        ConfigureForwardedHeaders(builder);
        ConfigureRateLimiting(builder);

        builder.Services.AddCors(options =>
        {
            options.AddPolicy("AllowAll", policy =>
            {
                policy.AllowAnyOrigin()
                    .AllowAnyMethod()
                    .AllowAnyHeader();
            });
        });

        builder.Services.AddOpenApi(options =>
        {
            options.AddDocumentTransformer((document, _, _) =>
            {
                document.Info = new OpenApiInfo
                {
                    Title = "KuGou Music API",
                    Version = "v1",
                    Description = "酷狗音乐API"
                };
                return Task.CompletedTask;
            });
        });
    }

    private static void ConfigureForwardedHeaders(WebApplicationBuilder builder)
    {
        var reverseProxyOptions = builder.Configuration
            .GetSection(KgWebReverseProxyOptions.SectionName)
            .Get<KgWebReverseProxyOptions>() ?? new KgWebReverseProxyOptions();

        builder.Services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            options.ForwardLimit = reverseProxyOptions.ForwardLimit;

            if (reverseProxyOptions.TrustAllProxies)
            {
                options.KnownIPNetworks.Clear();
                options.KnownProxies.Clear();
                return;
            }

            foreach (var proxy in reverseProxyOptions.KnownProxies)
            {
                if (IPAddress.TryParse(proxy, out var ip))
                    options.KnownProxies.Add(ip);
            }

            foreach (var network in reverseProxyOptions.KnownNetworks)
            {
                if (System.Net.IPNetwork.TryParse(network, out var ipNetwork))
                    options.KnownIPNetworks.Add(ipNetwork);
            }
        });
    }

    private static void ConfigureRateLimiting(WebApplicationBuilder builder)
    {
        var rateLimitOptions = builder.Configuration
            .GetSection(KgWebRateLimitOptions.SectionName)
            .Get<KgWebRateLimitOptions>() ?? new KgWebRateLimitOptions();

        var globalPermitLimit = rateLimitOptions.GlobalPermitLimit > 0 ? rateLimitOptions.GlobalPermitLimit : 300;
        var globalWindow = TimeSpan.FromSeconds(
            rateLimitOptions.GlobalWindowSeconds > 0 ? rateLimitOptions.GlobalWindowSeconds : 60);

        var authPermitLimit = rateLimitOptions.AuthStrictPermitLimit > 0 ? rateLimitOptions.AuthStrictPermitLimit : 10;
        var authWindow = TimeSpan.FromSeconds(
            rateLimitOptions.AuthStrictWindowSeconds > 0 ? rateLimitOptions.AuthStrictWindowSeconds : 60);

        var heavyPermitLimit = rateLimitOptions.HeavyIoPermitLimit > 0 ? rateLimitOptions.HeavyIoPermitLimit : 20;
        var heavyWindow = TimeSpan.FromSeconds(
            rateLimitOptions.HeavyIoWindowSeconds > 0 ? rateLimitOptions.HeavyIoWindowSeconds : 60);

        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = async (context, cancellationToken) =>
            {
                context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                context.HttpContext.Response.ContentType = "application/json; charset=utf-8";

                if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                {
                    context.HttpContext.Response.Headers.RetryAfter =
                        Math.Ceiling(retryAfter.TotalSeconds).ToString(CultureInfo.InvariantCulture);
                }

                await context.HttpContext.Response.WriteAsJsonAsync(
                    new ApiErrorResponse(0, "请求过于频繁，请稍后再试", 42900),
                    cancellationToken);
            };

            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    GetClientIpPartitionKey(httpContext),
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = globalPermitLimit,
                        Window = globalWindow,
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        QueueLimit = 0,
                        AutoReplenishment = true
                    }));

            options.AddPolicy(KgWebRateLimitOptions.AuthStrictPolicy, httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    GetClientIpPartitionKey(httpContext),
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = authPermitLimit,
                        Window = authWindow,
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        QueueLimit = 0,
                        AutoReplenishment = true
                    }));

            options.AddPolicy(KgWebRateLimitOptions.HeavyIoPolicy, httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    GetClientIpPartitionKey(httpContext),
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = heavyPermitLimit,
                        Window = heavyWindow,
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        QueueLimit = 0,
                        AutoReplenishment = true
                    }));
        });
    }

    private static void InitializeDatabase(WebApplication app)
    {
        using var scope = app.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<KgWebApiDbContext>();
        dbContext.Database.EnsureCreated();
        dbContext.Database.ExecuteSqlRaw(
            "PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL; PRAGMA busy_timeout = 5000;");
    }

    private static void ConfigurePipeline(WebApplication app, bool useSerilogRequestLogging)
    {
        app.UseForwardedHeaders();

        if (useSerilogRequestLogging)
            app.UseSerilogRequestLogging();

        app.UseHttpsRedirection();
        app.UseRouting();
        app.UseRateLimiter();
        app.UseMiddleware<KgWebSessionMiddleware>();
        //app.UseCors("AllowAll");

        if (app.Environment.IsDevelopment())
        {
            app.MapOpenApi();
            app.MapScalarApiReference(options =>
            {
                options.WithTitle("API 文档");
                options.WithTheme(ScalarTheme.Moon);
            });
        }

        app.MapControllers();
    }

    private static string NormalizeSqliteConnectionString(string rawConnectionString, string contentRootPath)
    {
        var csb = new SqliteConnectionStringBuilder(rawConnectionString);
        if (string.IsNullOrWhiteSpace(csb.DataSource))
            csb.DataSource = Path.Combine(contentRootPath, "App_Data", "kgwebapi.multisession.db");

        if (!rawConnectionString.Contains("Default Timeout", StringComparison.OrdinalIgnoreCase))
            csb.DefaultTimeout = 5;

        if (!string.Equals(csb.DataSource, ":memory:", StringComparison.OrdinalIgnoreCase) &&
            csb.Mode != SqliteOpenMode.Memory)
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(csb.DataSource));
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
        }

        return csb.ToString();
    }

    private static string GetClientIpPartitionKey(HttpContext httpContext)
    {
        var ip = httpContext.Connection.RemoteIpAddress;
        if (ip is null)
            return "unknown";

        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();

        return ip.ToString();
    }
}
