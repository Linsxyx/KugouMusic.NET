using System.Net;
using KuGou.Net;
using KuGou.Net.Clients;
using KuGou.Net.ExternalPlaylists;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Infrastructure.Http.Handlers;
using KuGou.Net.Protocol.Session;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace KgWebApi.Net.Services;

public static class WebApiKuGouServiceCollectionExtensions
{
    public static IServiceCollection AddWebApiKuGouServices(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<IKgWebSessionContext, KgWebSessionContext>();
        services.AddScoped<KgWebSessionPersistence>();
        services.AddScoped<ISessionPersistence>(sp => sp.GetRequiredService<KgWebSessionPersistence>());
        services.AddScoped<IKgWebSessionStore>(sp => sp.GetRequiredService<KgWebSessionPersistence>());
        services.AddScoped(_ => new CookieContainer());
        services.AddScoped<KgSessionManager>();
        services.AddScoped<KgSignatureHandler>();
        services.AddScoped<IKgTransport, WebApiKgTransport>();
        services.AddScoped<KuGouClient>();

        services.AddScoped(sp => sp.GetRequiredService<KuGouClient>().Album);
        services.AddScoped(sp => sp.GetRequiredService<KuGouClient>().Artist);
        services.AddScoped(sp => sp.GetRequiredService<KuGouClient>().Comment);
        services.AddScoped(sp => sp.GetRequiredService<KuGouClient>().Fm);
        services.AddScoped(sp => sp.GetRequiredService<KuGouClient>().Login);
        services.AddScoped(sp => sp.GetRequiredService<KuGouClient>().Lyric);
        services.AddScoped(sp => sp.GetRequiredService<KuGouClient>().Playlist);
        services.AddScoped(sp => sp.GetRequiredService<KuGouClient>().Rank);
        services.AddScoped(sp => sp.GetRequiredService<KuGouClient>().Recommend);
        services.AddScoped(sp => sp.GetRequiredService<KuGouClient>().Device);
        services.AddScoped(sp => sp.GetRequiredService<KuGouClient>().Report);
        services.AddScoped(sp => sp.GetRequiredService<KuGouClient>().Search);
        services.AddScoped(sp => sp.GetRequiredService<KuGouClient>().Song);
        services.AddScoped(sp => sp.GetRequiredService<KuGouClient>().User);

        services.AddSingleton<IExternalPlaylistParser, ExternalPlaylistParser>();
        services.AddSingleton<IExternalPlaylistParseStrategy, NeteasePlaylistParseStrategy>();
        services.AddSingleton<IExternalPlaylistParseStrategy, QqMusicPlaylistParseStrategy>();

        return services;
    }
}
