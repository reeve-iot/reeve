using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.BabyMonitor;
using Reeve.Application.Generations;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Cameras.Motion;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.DependencyInjection;

public static class BabyMonitorServiceCollectionExtensions
{
    public static IServiceCollection AddBabyMonitor(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<BabyMonitorOptions>().Bind(configuration.GetSection(BabyMonitorOptions.SectionName))
            .ValidateAnnotations<BabyMonitorOptions, BabyMonitorOptionsAnnotationsValidator>(BabyMonitorOptions.SectionName).Validate(options => options.HeartbeatIntervalSeconds * 2 < options.SessionTtlSeconds,
                "BabyMonitor:HeartbeatIntervalSeconds must be less than half of SessionTtlSeconds.").ValidateOnStart();
        services.AddScoped<IBabyMonitorUseAccess, BabyMonitorUseAccess>();
        services.AddScoped<IBabyMonitorSessionService, BabyMonitorSessionService>();
        services.AddScoped<IBabyMonitorProfileService, BabyMonitorProfileService>();
        services.AddSingleton<IBabyMonitorCameraReader, BabyMonitorCameraReader>();
        services.AddSingleton<IBabyMonitorPictureProbe, BabyMonitorPictureProbe>();
        services.AddSingleton<BabyMonitorSoundIngest>();
        services.AddSingleton<IBabyMonitorListeningIngest>(sp => sp.GetRequiredService<BabyMonitorSoundIngest>());
        services.AddHostedService<BabyMonitorSoundIngestHostedService>();
        services.AddSingleton(sp => new BabyMonitorRooms(
            sp.GetRequiredService<IConfigView<BabyMonitorHousehold>>(),
            sp.GetRequiredService<IBabyMonitorCameraReader>(),
            sp.GetRequiredService<ICameraMotionReader>(),
            sp.GetRequiredService<IBabyMonitorPictureProbe>(),
            sp.GetRequiredService<IBabyMonitorMessageSender>(),
            sp.GetRequiredService<IOptions<BabyMonitorOptions>>(),
            TimeProvider.System,
            ProcessStartedAt(),
            sp.GetRequiredService<ILogger<BabyMonitorRoom>>()));
        services.AddBackendSiloService<BabyMonitorRooms>();
        return services;
    }

    private static DateTimeOffset ProcessStartedAt()
    {
        using var process = Process.GetCurrentProcess();
        return process.StartTime;
    }
}
