using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Workloads.HostSettings;

namespace Reeve.Infrastructure.Cameras.MediaPlane;

internal static class MediaPlaneRegistration
{
    public static IServiceCollection AddMediaPlaneLocation(this IServiceCollection services)
    {
        services.AddSingleton<MediaPlaneLocation>();
        services.AddSingleton<IMediaPlaneSettings>(sp => sp.GetRequiredService<MediaPlaneLocation>());
        services.AddConfigReaction<DeploymentState>(sp =>
        {
            var location = sp.GetRequiredService<MediaPlaneLocation>();
            return (_, ct) => location.RefreshAsync(ct);
        });
        services.AddConfigReaction<WorkloadSettingsSnapshot>(sp =>
        {
            var location = sp.GetRequiredService<MediaPlaneLocation>();
            return (_, ct) => location.RefreshAsync(ct);
        });
        return services;
    }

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

        services.AddHttpClient<MediaPlaneWhepClient>(client =>
            {
                client.Timeout = Timeout.InfiniteTimeSpan;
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
