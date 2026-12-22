using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Bootstrap;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Configuration.Managed;

namespace Reeve.Infrastructure.DependencyInjection;

public static partial class ServiceCollectionExtensions
{
    private static void RegisterHostRuntime(IServiceCollection services, IConfiguration configuration)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddDeploymentCapabilities(configuration);
        services.AddSingleton<Reeve.Application.Versioning.IHostRuntimeVersion>(sp => new Reeve.Application.Versioning.HostRuntimeVersion(
            Environment.Version.Major,
            sp.GetRequiredService<Reeve.Application.Versioning.IAppVersionProvider>().Version,
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<Reeve.Infrastructure.Versioning.CompatibilityOptions>>().Value.CompatibilityEnforcement
                == Reeve.Application.Versioning.CompatibilityEnforcementMode.Warn));
    }

    private static void RegisterBootRecovery(IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddOptions<BootstrapOptions>()
            .Bind(configuration.GetSection(BootstrapOptions.SectionName))
            .ValidateAnnotations<BootstrapOptions, BootstrapOptionsAnnotationsValidator>(BootstrapOptions.SectionName);
        services.AddSingleton<IBootStateStore, DbBootStateStore>();

        services.AddSingleton<IReplicaBootStateStore, ReplicaBootStateStore>();

        services.AddSingleton<Reeve.Infrastructure.Cluster.IRecoveryHostTerminator>(sp =>
            new Reeve.Infrastructure.Cluster.HostLifetimeRecoveryTerminator(
                sp.GetRequiredService<IHostApplicationLifetime>(), TimeProvider.System,
                sp.GetRequiredService<ILogger<Reeve.Infrastructure.Cluster.HostLifetimeRecoveryTerminator>>()));
        services.AddSingleton<IRunningReplicas>(sp => new Reeve.Infrastructure.Cluster.ClusterRunningReplicas(
            sp.GetRequiredService<Reeve.Cluster.IClusterStatus>(), TimeProvider.System));
        services.AddSingleton<Reeve.Infrastructure.Cluster.RecoveryRestartCoordinator>();
        services.AddHostedService<Reeve.Infrastructure.Cluster.RecoveryRestartRelayHandler>();
    }

    private static void RegisterHosting(IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddOptions<HostingOptions>()
            .Bind(configuration.GetSection(HostingOptions.SectionName))
            .Validate(options => options.IsInRange, HostingOptions.RangeMessage)
            .Validate(options => options.IsStartupInRange, HostingOptions.StartupRangeMessage);
        services.AddOptions<HostOptions>().Configure<IOptions<HostingOptions>>(
            (target, source) =>
            {
                target.ShutdownTimeout = TimeSpan.FromSeconds(source.Value.ShutdownTimeoutSeconds);
                target.StartupTimeout = TimeSpan.FromSeconds(source.Value.StartupTimeoutSeconds);
                target.ServicesStartConcurrently = false;
            });
    }

    private static void RegisterApplicationDefaults(IServiceCollection services, IConfiguration configuration)
    {
        services.TryAddSingleton<Reeve.Application.Bootstrap.ISafeModeState>(
            new Reeve.Application.Bootstrap.SafeModeState(false, null));

        services
            .AddOptions<ApplicationOptions>()
            .Bind(configuration.GetSection(ApplicationOptions.SectionName));
    }
}
