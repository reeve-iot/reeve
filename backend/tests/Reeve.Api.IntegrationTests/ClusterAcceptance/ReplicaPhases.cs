using Microsoft.Extensions.DependencyInjection;
using Reeve.Cluster;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

internal static class ReplicaPhases
{
    public static ReplicaPhase PhaseOf(IServiceProvider host) => host.GetRequiredService<IReplicaPhase>().Current;

    public static async Task WaitForPhaseAsync(IServiceProvider host, ReplicaPhase phase, TimeSpan bound)
    {
        var source = host.GetRequiredService<IReplicaPhase>();
        using var cancellation = new CancellationTokenSource(bound);
        var seen = source.Current;
        try
        {
            while (seen != phase)
            {
                seen = await source.WaitForChangeAsync(seen, cancellation.Token);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            throw new TimeoutException($"The host did not reach {phase} within {bound.TotalSeconds:0} s: it is {source.Current}.");
        }
    }

    public static async Task WaitUntilNotAsync(IServiceProvider host, ReplicaPhase phase, TimeSpan bound)
    {
        var source = host.GetRequiredService<IReplicaPhase>();
        using var cancellation = new CancellationTokenSource(bound);
        var seen = source.Current;
        try
        {
            while (seen == phase)
            {
                seen = await source.WaitForChangeAsync(seen, cancellation.Token);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            throw new TimeoutException($"The host still reads {phase} after {bound.TotalSeconds:0} s.");
        }
    }
}

internal static class Waits
{
    public static readonly TimeSpan Deferred = TimeSpan.FromSeconds(60);

    public static Task UntilAsync(Func<bool> condition, string because, TimeSpan? bound = null) =>
        UntilAsync(() => Task.FromResult(condition()), because, bound);

    public static async Task UntilAsync(Func<Task<bool>> condition, string because, TimeSpan? bound = null)
    {
        var limit = bound ?? Deferred;
        using var cancellation = new CancellationTokenSource(limit);
        while (!await condition())
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), cancellation.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"Not within {limit.TotalSeconds:0} s: {because}.");
            }
        }
    }
}
