using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

internal static class FenceSteps
{
    public static Task<long> LeavesServingAsync(IServiceProvider host)
    {
        var phase = host.GetRequiredService<IReplicaPhase>();
        return WaitAsync();

        async Task<long> WaitAsync()
        {
            await phase.WaitForChangeAsync(ReplicaPhase.Serving, CancellationToken.None);
            return Stopwatch.GetTimestamp();
        }
    }

    public static Task<long> DispatchClosesAsync(IServiceProvider host)
    {
        var closed = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.GetRequiredService<ReplicaEligibility>().EligibleToken.UnsafeRegister(_ => closed.TrySetResult(Stopwatch.GetTimestamp()), null);
        return closed.Task;
    }

    public static Task<long> AbortsConnectionsAsync(IServiceProvider host) =>
        ((StampedFenceSink)host.GetRequiredService<IFenceSink>()).NextAsync();

    internal static void Install(IServiceCollection services)
    {
        var index = FindSink(services);
        var sinkType = services[index].ImplementationType
            ?? throw new InvalidOperationException("The host's fence sink is not registered by type.");
        services[index] = ServiceDescriptor.Singleton<IFenceSink>(
            provider => new StampedFenceSink((IFenceSink)ActivatorUtilities.CreateInstance(provider, sinkType)));
    }

    private static int FindSink(IServiceCollection services)
    {
        for (var i = 0; i < services.Count; i++)
        {
            if (services[i].ServiceType == typeof(IFenceSink) && !services[i].IsKeyedService)
            {
                return i;
            }
        }

        throw new InvalidOperationException("The host registers no IFenceSink to stamp.");
    }

    public static string ReplicaIdOf(IServiceProvider host) =>
        host.GetRequiredService<Microsoft.Extensions.Options.IOptions<ClusterOptions>>().Value.ReplicaId!;

    public static IServiceProvider HostOf(ClusterAcceptanceFactory factory, string replicaId) =>
        factory.Hosts.Single(host => ReplicaIdOf(host) == replicaId);
}

internal sealed class StampedFenceSink(IFenceSink inner) : IFenceSink
{
    private TaskCompletionSource<long> next = NewStamp();

    public Task<long> NextAsync() => Volatile.Read(ref next).Task;

    public ValueTask AbortConnectionsAsync(CancellationToken cancellationToken)
    {
        Interlocked.Exchange(ref next, NewStamp()).TrySetResult(Stopwatch.GetTimestamp());
        return inner.AbortConnectionsAsync(cancellationToken);
    }

    private static TaskCompletionSource<long> NewStamp() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
