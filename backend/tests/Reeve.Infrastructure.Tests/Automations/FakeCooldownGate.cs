using System.Collections.Concurrent;
using Reeve.Application.Abstractions;

namespace Reeve.Infrastructure.Tests.Automations;

internal sealed class FakeCooldownGate : ICooldownGate
{
    private readonly ConcurrentDictionary<string, TimeSpan> _claims = new(StringComparer.Ordinal);

    public IReadOnlyCollection<string> ClaimedKeys => _claims.Keys.ToArray();

    public Task<bool> TryClaimAsync(string key, TimeSpan window, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_claims.TryAdd(key, window));
    }

    public void Expire(string key) => _claims.TryRemove(key, out _);

    public void ExpireEverything() => _claims.Clear();
}
