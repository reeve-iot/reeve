using System.Collections.Concurrent;
using Reeve.Application.Secrets;

namespace Reeve.Infrastructure.Plugins;

internal sealed record SecretWait(string Reference, string Reason);

internal sealed class SecretReferenceWaitTracker
{
    private readonly ConcurrentDictionary<Guid, SecretWait> waits = new();

    public IReadOnlyCollection<Guid> InstanceIds => [.. waits.Keys];

    public (SecretWait Wait, bool ReasonChanged) RecordFailure(Guid instanceId, string reference, SecretProviderFailureKind failureKind)
    {
        var wait = new SecretWait(reference, $"Waiting for secret reference '{reference}': {failureKind}.");
        var changed = !waits.TryGetValue(instanceId, out var current) || !string.Equals(current.Reason, wait.Reason, StringComparison.Ordinal);
        waits[instanceId] = wait;
        return (wait, changed);
    }

    public bool TryGet(Guid instanceId, out SecretWait wait) => waits.TryGetValue(instanceId, out wait!);

    public bool Clear(Guid instanceId) => waits.TryRemove(instanceId, out _);

    public IReadOnlyList<KeyValuePair<Guid, SecretWait>> Snapshot() => waits.ToArray();
}
