using Microsoft.Extensions.DependencyInjection;
using Reeve.Egress;

namespace Reeve.Infrastructure.Cameras;

internal static class CameraProxyClientRegistration
{
    public static IServiceCollection AddCameraProxyClient(this IServiceCollection services) =>
        services.AddCameraProxyClient(TimeSpan.FromSeconds(5));

    internal static IServiceCollection AddCameraProxyClient(this IServiceCollection services, TimeSpan connectTimeout)
    {
        services.AddHttpClient<CameraProxyClient>(client =>
            {
                client.Timeout = Timeout.InfiniteTimeSpan;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new ConnectionCloseHandler(() => new SocketsHttpHandler
            {
                ConnectTimeout = connectTimeout,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                AllowAutoRedirect = false,
            }));

        return services;
    }
}
