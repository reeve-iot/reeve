using Reeve.Infrastructure.Plugins.Cluster.PoolForward;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class CallbackBlockReveal(RevealCallbackSender sender) : IPooledBlockReveal
{
    public async ValueTask<IReadOnlyDictionary<string, string>?> RevealAsync(string input, CancellationToken cancellationToken) =>
        await sender.RevealAsync(input, cancellationToken).ConfigureAwait(false);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
