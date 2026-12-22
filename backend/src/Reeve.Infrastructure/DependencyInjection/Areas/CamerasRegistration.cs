using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.DependencyInjection;

public static partial class ServiceCollectionExtensions
{
    private static void RegisterCameraMotion(IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddOptions<CameraMotionOptions>()
            .Bind(configuration.GetSection(CameraMotionOptions.SectionName))
            .ValidateAnnotations<CameraMotionOptions, CameraMotionOptionsAnnotationsValidator>(CameraMotionOptions.SectionName)
            .ValidateOnStart();
        services.AddSingleton<Reeve.Infrastructure.Cameras.Motion.IMotionStretchStore>(sp =>
            new Reeve.Infrastructure.Cameras.Motion.RedisMotionStretchStore(sp.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>()));
        services.AddSingleton<Reeve.Infrastructure.Cameras.Motion.ICameraMotionReader>(sp =>
            new Reeve.Infrastructure.Cameras.Motion.RedisCameraMotionReader(sp.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>()));
        services.AddSingleton<Reeve.Infrastructure.Cameras.Motion.IMotionStretchLedger>(sp =>
            new Reeve.Infrastructure.Cameras.Motion.RedisMotionStretchLedger(sp.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>()));
        services.AddSingleton<Reeve.Infrastructure.Cameras.Motion.IMotionCameraCheck, Reeve.Infrastructure.Cameras.Motion.DatabaseMotionCameraCheck>();
        services.AddSingleton<Reeve.Infrastructure.Cameras.Motion.IMotionEdgePublisher>(sp =>
            new Reeve.Infrastructure.Cameras.Motion.MotionEdgePublisher(sp.GetRequiredService<Reeve.Infrastructure.Plugins.DeviceEventEdgePublisher>()));
        services.AddSingleton(sp => new Reeve.Infrastructure.Cameras.Motion.MotionStretchCloser(
            sp.GetRequiredService<Reeve.Infrastructure.Cameras.Motion.IMotionStretchLedger>(),
            sp.GetRequiredService<Reeve.Infrastructure.Cameras.Motion.IMotionCameraCheck>(),
            sp.GetRequiredService<Reeve.Infrastructure.Cameras.Motion.IMotionEdgePublisher>(),
            TimeProvider.System,
            sp.GetRequiredService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>(),
            sp.GetRequiredService<ILogger<Reeve.Infrastructure.Cameras.Motion.MotionStretchCloser>>()));
        services.AddSingleton<Reeve.Infrastructure.Cameras.Motion.IMotionStretchOpener>(sp =>
            new Reeve.Infrastructure.Cameras.Motion.MotionStretchOpener(
                sp.GetRequiredService<Reeve.Infrastructure.Cameras.Motion.IMotionStretchLedger>(),
                sp.GetRequiredService<Reeve.Infrastructure.Cameras.Motion.MotionStretchCloser>(),
                sp.GetRequiredService<Reeve.Infrastructure.Cameras.Motion.IMotionEdgePublisher>(),
                TimeProvider.System,
                sp.GetRequiredService<ILogger<Reeve.Infrastructure.Cameras.Motion.MotionStretchOpener>>()));
        services.AddHostedService(sp => new Reeve.Infrastructure.Cameras.Motion.MotionStretchProbe(
            sp.GetRequiredService<Reeve.Infrastructure.Cameras.Motion.MotionStretchCloser>(),
            TimeProvider.System,
            sp.GetRequiredService<ILogger<Reeve.Infrastructure.Cameras.Motion.MotionStretchProbe>>()));
        services.AddSingleton<Reeve.Infrastructure.Cameras.Motion.ICameraMotionGate>(sp => new Reeve.Infrastructure.Cameras.Motion.CameraMotionGate(
            sp.GetRequiredService<Reeve.Infrastructure.Cameras.Motion.IMotionStretchStore>(),
            sp.GetRequiredService<Reeve.Infrastructure.Cameras.Motion.IMotionStretchOpener>(),
            TimeProvider.System,
            sp.GetRequiredService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>(),
            sp.GetRequiredService<ILogger<Reeve.Infrastructure.Cameras.Motion.CameraMotionGate>>()));
        services.AddSingleton<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(sp => new Reeve.Infrastructure.Cameras.Motion.CameraPtzQuietWindow(
            sp.GetRequiredService<Reeve.Infrastructure.Cameras.Motion.IMotionStretchStore>(),
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<Reeve.Infrastructure.Configuration.CameraMotionOptions>>(),
            TimeProvider.System,
            sp.GetRequiredService<ILogger<Reeve.Infrastructure.Cameras.Motion.CameraPtzQuietWindow>>()));
    }

    private static void RegisterMediaPlane(IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<Reeve.Infrastructure.Cameras.ICameraMediaAccess, Reeve.Infrastructure.Cameras.CameraMediaAccess>();
        services.AddScoped<Reeve.Infrastructure.Cameras.CameraMediaOriginResolver>();
        services.AddSingleton<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneIngestPeers>();
        services.AddClusterStatusSection<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneIngestStatusSection>();
        services.AddScoped<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneCameraPaths>();
        services.AddSingleton<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneCameraCodecs>();
        services.AddScoped<Reeve.Infrastructure.Cameras.ICameraTransportObstacles,
            Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneTransportObstacles>();
        services.AddScoped<Reeve.Infrastructure.Cameras.ICameraMediaOriginResolver>(sp =>
            new Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneCameraMediaOriginResolver(
                sp.GetRequiredService<Reeve.Infrastructure.Cameras.CameraMediaOriginResolver>(),
                sp.GetRequiredService<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneCameraPaths>(),
                sp.GetRequiredService<Reeve.Infrastructure.Cameras.MediaPlane.Go2RtcRemuxClient>(),
                sp.GetRequiredService<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneCameraCodecs>(),
                sp.GetRequiredService<Reeve.Infrastructure.Cameras.MediaPlane.IMediaPlaneSettings>(),
                sp.GetRequiredService<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneSwitches>(),
                sp.GetRequiredService<ILogger<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneCameraMediaOriginResolver>>()));
        services.AddScoped<Reeve.Infrastructure.Cameras.CameraWebRtcSessionOpener>();
        services.AddScoped<Reeve.Infrastructure.Cameras.ICameraWebRtcSessionOpener>(sp =>
            new Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneWebRtcSessionOpener(
                sp.GetRequiredService<Reeve.Infrastructure.Cameras.CameraWebRtcSessionOpener>(),
                sp.GetRequiredService<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneCameraPaths>(),
                sp.GetRequiredService<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneWhepClient>(),
                sp.GetRequiredService<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneIngestSessions>(),
                sp.GetRequiredService<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneSwitches>(),
                sp.GetRequiredService<Reeve.Application.Cameras.MediaPlane.IViewerNegotiationRecorder>(),
                sp.GetRequiredService<ISystemClock>(),
                sp.GetRequiredService<ILogger<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneWebRtcSessionOpener>>()));
        Reeve.Infrastructure.Cameras.CameraProxyClientRegistration.AddCameraProxyClient(services);
        Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneRegistration.AddMediaPlaneClients(services);
        services.AddScoped<Reeve.Infrastructure.Cameras.MediaPlane.IMediaPlanePathSweep,
            Reeve.Infrastructure.Cameras.MediaPlane.MediaPlanePathReconciler>();
        services.AddReeveJob<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlanePathSweepJob>(Reeve.Infrastructure.Cameras.MediaPlane.MediaPlanePathSweepJob.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.Anywhere);

        services.AddScoped<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneIngestNegotiator>(sp =>
            new Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneIngestNegotiator(
                sp.GetRequiredService<Reeve.Infrastructure.Cameras.CameraWebRtcSessionOpener>(),
                sp.GetRequiredService<Reeve.Infrastructure.Cameras.MediaPlane.IMediaPlaneSettings>(),
                sp.GetRequiredService<ILogger<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneIngestNegotiator>>()));

        services.AddSingleton(sp =>
            new Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneIngestSessions(
                sp.GetRequiredService<IOptions<CameraMediaPlaneOptions>>().Value.IngestCapacity,
                sp.GetRequiredService<ILogger<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneIngestSessions>>()));
        services.AddSingleton<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneHardwareProbeCache>();
        services.AddSingleton<Reeve.Infrastructure.Cameras.MediaPlane.IMediaPlaneCredentials, Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneCredentials>();
        services.AddSingleton<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneLocation>();
        services.AddSingleton<Reeve.Infrastructure.Cameras.MediaPlane.IMediaPlaneSettings>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneLocation>());
        services.AddHostedService<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneLocationRefresher>();
        services.AddSingleton<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneSwitches>();
        services.AddScoped<Reeve.Application.Cameras.IMediaPlaneAdministrationService,
            Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneAdministrationService>();
        services.AddSingleton<
            Reeve.Infrastructure.Integrations.MatterBridge.IMatterBridgeMediaTicketService,
            Reeve.Infrastructure.Integrations.MatterBridge.MatterBridgeMediaTicketService>();
        services
            .AddOptions<CameraMediaOptions>()
            .Bind(configuration.GetSection(CameraMediaOptions.SectionName));

        services
            .AddOptions<CameraMediaPlaneOptions>()
            .Bind(configuration.GetSection(CameraMediaPlaneOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<Microsoft.Extensions.Options.IValidateOptions<CameraMediaPlaneOptions>, CameraMediaPlaneOptionsValidator>();
        services.AddSingleton<Reeve.Application.Cameras.MediaPlane.IViewerIceServers,
            Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneViewerIceServers>();
        services.AddSingleton<Reeve.Application.Telemetry.MediaPlaneMetrics>();
        services.AddSingleton<Reeve.Application.Cameras.MediaPlane.IViewerNegotiationRecorder,
            Reeve.Infrastructure.Cameras.MediaPlane.ViewerNegotiationRecorder>();
        services.AddScoped<Reeve.Application.Cameras.MediaPlane.IViewerNegotiationStore,
            Reeve.Infrastructure.Cameras.MediaPlane.ViewerNegotiationStore>();
    }

    private static void RegisterCameraViewerSlots(IServiceCollection services)
    {
        services.AddSingleton<Reeve.Infrastructure.Cameras.ICameraViewerSlotGate, Reeve.Infrastructure.Cameras.ClusterCameraViewerSlotGate>();
    }
}
