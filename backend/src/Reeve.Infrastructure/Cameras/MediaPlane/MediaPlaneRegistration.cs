using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.Cameras.MediaPlane;

internal static class MediaPlaneRegistration
{
    public static IServiceCollection AddMediaPlaneClients(this IServiceCollection services)
    {
        services.AddSingleton(_ => new MediaPlaneAddRefusals(TimeProvider.System));
        services.AddSingleton(_ => new MediaPlaneUnreadyPaths(TimeProvider.System));
        services.AddSingleton<MediaPlaneRegisteredCredentials>();
        services.AddHttpClient<MediaMtxControlClient>(client =>
            {
                client.Timeout = TimeSpan.FromSeconds(10);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                ConnectTimeout = TimeSpan.FromSeconds(5),
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                AllowAutoRedirect = false,
            });

        services.AddHttpClient<Go2RtcRemuxClient>(client =>
            {
                client.Timeout = TimeSpan.FromSeconds(10);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                ConnectTimeout = TimeSpan.FromSeconds(5),
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                AllowAutoRedirect = false,
            });

        services.AddHttpClient<MediaPlaneWhepClient>((sp, client) =>
            {
                client.Timeout = sp.GetRequiredService<IOptions<CameraMediaPlaneOptions>>().Value.WhepWait;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                ConnectTimeout = TimeSpan.FromSeconds(5),
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                AllowAutoRedirect = false,
            });

        return services;
    }
}
