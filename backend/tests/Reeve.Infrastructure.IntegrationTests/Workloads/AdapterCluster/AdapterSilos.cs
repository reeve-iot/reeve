using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Infrastructure.BackendCluster.Link;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Sessions;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.AdapterCluster;

internal static class AdapterSilos
{
    private const string TokenPrefix = "token-of-";

    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(1);

    public static IServiceCollection AddAdapterSessions(this IServiceCollection services)
    {
        services.AddClusterBus();
        services.AddOptions<WorkloadGatewayOptions>();
        services.AddSingleton<SharedClock>();
        services.AddSingleton<ISystemClock>(provider => provider.GetRequiredService<SharedClock>());
        services.AddSingleton<IWorkloadClock>(provider => provider.GetRequiredService<SharedClock>());

        services.AddSingleton<IWorkloadCommandAwaiter, InProcessWorkloadCommandAwaiter>();
        services.AddSingleton<WorkloadSessionRegistry>();
        services.AddSingleton<IWorkloadSessionRegistry>(provider => provider.GetRequiredService<WorkloadSessionRegistry>());
        services.AddSingleton(Substitute.For<IWorkloadReconcileNudge>());
        services.AddHostedService<AdapterSessionReconcile>();
        services.AddReplicaRequestHandler<AdapterSessionRequestHandler, ReadAdapterSessions, WorkloadSessionInfo[]>();
        services.AddReplicaRequestHandler<AdapterSessionRequestHandler, SendAdapterCommand, WorkloadCommandAwaitOutcome>();
        services.AddReplicaRequestHandler<AdapterSessionRequestHandler, CloseAdapterSession, bool>();

        services.AddSingleton(Substitute.For<IWorkloadDeviceIngestionResolver>());
        services.AddSingleton(Substitute.For<IWorkloadDiscoveryCandidateSink>());
        services.AddSingleton(Substitute.For<IPluginDataFrameRouter>());
        services.AddSingleton<DevicePipelineWorkloadSessionSink>();
        services.AddSingleton<IWorkloadSessionSink>(provider => provider.GetRequiredService<DevicePipelineWorkloadSessionSink>());

        services.AddSingleton(Tokens());
        services.AddSingleton(OpenRateLimiter());
        services.AddSingleton<SiloGateway>();
        services.AddHostedService(provider => provider.GetRequiredService<SiloGateway>());
        return services;
    }

    public static string TokenOf(Guid workloadId) => TokenPrefix + workloadId;

    public static SiloGateway Gateway(this ClusterSilo silo) => silo.Main.GetRequiredService<SiloGateway>();

    public static WorkloadSessionRegistry Sessions(this ClusterSilo silo) => silo.Main.GetRequiredService<WorkloadSessionRegistry>();

    public static Task EverySiloFindsAsync(this BackendTestCluster cluster, Guid workloadId, ClusterSilo holder) =>
        cluster.EverySiloLocatesAsync(
            workloadId, silo => silo == holder ? new AdapterSessionLocation.Here() : new AdapterSessionLocation.At(holder.Replicas.Self.ReplicaId));

    public static Task NoSiloFindsAsync(this BackendTestCluster cluster, Guid workloadId) =>
        cluster.EverySiloLocatesAsync(workloadId, _ => new AdapterSessionLocation.Nowhere());

    private static async Task EverySiloLocatesAsync(
        this BackendTestCluster cluster, Guid workloadId, Func<ClusterSilo, AdapterSessionLocation> expected)
    {
        foreach (var silo in cluster.Silos)
        {
            await Spin.UntilAsync(
                async () => await silo.Sessions().LocateAsync(workloadId) == expected(silo),
                Generous,
                $"{silo.Name} does not locate the adapter as {expected(silo)}");
        }
    }

    private static IWorkloadTokenService Tokens()
    {
        var tokens = Substitute.For<IWorkloadTokenService>();
        tokens.ResolveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(call => TokenInfoOf(call.Arg<string>()));
        tokens.ResolveStrictAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(call => TokenInfoOf(call.Arg<string>()));
        return tokens;
    }

    private static WorkloadTokenInfo? TokenInfoOf(string token)
    {
        var workloadId = Guid.Parse(token[TokenPrefix.Length..]);
        return new WorkloadTokenInfo(workloadId, workloadId, "token", DateTimeOffset.UnixEpoch, null, null, IsActive: true);
    }

    private static IWorkloadHandshakeRateLimiter OpenRateLimiter()
    {
        var limiter = Substitute.For<IWorkloadHandshakeRateLimiter>();
        limiter.TryAcquireAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(true);
        return limiter;
    }

    private sealed class SharedClock(TimeProvider time) : ISystemClock, IWorkloadClock
    {
        public DateTimeOffset UtcNow => time.GetUtcNow();
    }
}
