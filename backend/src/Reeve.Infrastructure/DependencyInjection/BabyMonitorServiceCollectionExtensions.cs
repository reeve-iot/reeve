using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.BabyMonitor;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Configuration;
using StackExchange.Redis;

namespace Reeve.Infrastructure.DependencyInjection;

public static class BabyMonitorServiceCollectionExtensions
{
    public static IServiceCollection AddBabyMonitor(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<BabyMonitorOptions>().Bind(configuration.GetSection(BabyMonitorOptions.SectionName))
            .ValidateAnnotations<BabyMonitorOptions, BabyMonitorOptionsAnnotationsValidator>(BabyMonitorOptions.SectionName).Validate(options => options.HeartbeatIntervalSeconds * 2 < options.SessionTtlSeconds,
                "BabyMonitor:HeartbeatIntervalSeconds must be less than half of SessionTtlSeconds.").ValidateOnStart();
        services.AddSingleton<BabyMonitorRedisTime>();
        services.AddSingleton<IBabyMonitorClock>(provider => provider.GetRequiredService<BabyMonitorRedisTime>());
        services.AddSingleton<RedisBabyMonitorSessionStore>();
        services.AddSingleton<IBabyMonitorSessionStore>(provider => provider.GetRequiredService<RedisBabyMonitorSessionStore>());
        services.AddScoped<IBabyMonitorUseAccess, BabyMonitorUseAccess>();
        services.AddScoped<BabyMonitorStateReader>();
        services.AddScoped<IBabyMonitorSessionService>(sp => ActivatorUtilities.CreateInstance<BabyMonitorSessionService>(sp));
        services.AddScoped<IBabyMonitorProfileService, BabyMonitorProfileService>();
        services.AddSingleton(sp => new RedisBabyMonitorStateStore(sp.GetRequiredService<IConnectionMultiplexer>(), TimeProvider.System));
        services.AddSingleton<IBabyMonitorStateStore>(sp => sp.GetRequiredService<RedisBabyMonitorStateStore>());
        services.AddSingleton<RedisBabyMonitorStream>();
        services.AddSingleton<IBabyMonitorStream>(sp => sp.GetRequiredService<RedisBabyMonitorStream>());
        services.AddSingleton<IBabyMonitorMotionReader, BabyMonitorMotionReader>();
        services.AddSingleton<IBabyMonitorProfileSource, BabyMonitorProfileSource>();
        services.AddSingleton<IBabyMonitorSoundClaim>(sp => new ClusterBabyMonitorSoundClaim(sp.GetRequiredService<Reeve.Infrastructure.Cluster.WindowClaim>()));
        services.AddSingleton<IBabyMonitorCameraIndex>(sp => new BabyMonitorCameraIndex(
            sp.GetRequiredService<IBabyMonitorProfileSource>(),
            sp.GetRequiredService<IOptions<BabyMonitorOptions>>(),
            sp.GetRequiredService<ILogger<BabyMonitorCameraIndex>>(),
            TimeProvider.System));
        services.AddSingleton<BabyMonitorSoundIngest>();
        services.AddHostedService<BabyMonitorSoundIngestHostedService>();
        services.AddSingleton<IBabyMonitorDispatcher>(sp => new BabyMonitorDispatcher(sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<IBabyMonitorMessageSender>(), sp.GetRequiredService<IBabyMonitorSessionStore>(), TimeProvider.System, sp.GetRequiredService<ILogger<BabyMonitorDispatcher>>()));
        services.AddSingleton<BabyMonitorPictureBoard>();
        services.AddSingleton<IBabyMonitorPictureProbe, BabyMonitorPictureProbe>();
        services.AddSingleton<BabyMonitorPictureProbeLoop>();
        services.AddSingleton<BabyMonitorEvaluator>();
        services.AddReeveUnit<BabyMonitorEvaluatorOwnedUnit>(BabyMonitorEvaluatorOwnedUnit.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.NotInSafeMode);
        return services;
    }
}
