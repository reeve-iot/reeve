using Microsoft.Extensions.Logging;
using Orleans.Runtime;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.PluginHost.Grains;

namespace Reeve.Infrastructure.Plugins.Pools;

public sealed record PoolRuntime(PoolObserved? Observed, IReadOnlyDictionary<Guid, IReadOnlyList<SiloAddress>>? Activations)
{
    public static readonly PoolRuntime Unread = new(null, null);
}

public sealed partial class PoolRuntimeReader(
    Func<IPoolClientRoster> clients,
    Func<IPoolSupervisors> supervisors,
    IPoolActivations activations,
    TimeProvider clock,
    ILogger<PoolRuntimeReader> logger)
{
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    public async Task<PoolRuntime> ReadAsync(string poolId, IReadOnlyCollection<Guid> instanceIds, CancellationToken cancellationToken)
    {
        if (clients().Connected().FirstOrDefault(connected => string.Equals(connected.PoolId, poolId, StringComparison.Ordinal)) is not { } pool)
        {
            return PoolRuntime.Unread;
        }

        using var limit = new CancellationTokenSource(Deadline, clock);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        var observing = AnsweredAsync(poolId, () => supervisors().ObserveAsync(pool, bound.Token), bound.Token, cancellationToken);
        var placing = AnsweredAsync(poolId, () => activations.ReadAsync(pool, instanceIds, bound.Token), bound.Token, cancellationToken);
        await Task.WhenAll(observing, placing).ConfigureAwait(false);
        return new PoolRuntime(await observing.ConfigureAwait(false), await placing.ConfigureAwait(false));
    }

    private async Task<T?> AnsweredAsync<T>(string poolId, Func<Task<T>> ask, CancellationToken bound, CancellationToken caller)
        where T : class
    {
        try
        {
            return await ask().WaitAsync(bound).ConfigureAwait(false);
        }
        catch (Exception exception) when (!caller.IsCancellationRequested && exception is not OutOfMemoryException)
        {
            LogUnread(logger, exception, poolId);
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "The pool '{PoolId}' did not say what runs in it.")]
    private static partial void LogUnread(ILogger logger, Exception exception, string poolId);
}
