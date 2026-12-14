using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class CallbackBlockReveal(RevealCallbackSender sender, IKnownSecretRegistry knownSecrets, string place) : IPooledBlockReveal
{
    public async ValueTask<IReadOnlyDictionary<string, string>?> RevealAsync(string input, CancellationToken cancellationToken)
    {
        var values = await sender.RevealAsync(input, cancellationToken).ConfigureAwait(false);
        if (values is not null)
        {
            foreach (var (key, value) in values)
            {
                knownSecrets.Register($"{place}:{input}:{key}", value);
            }
        }

        return values;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
