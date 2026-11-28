using System.Collections.Concurrent;
using Reeve.Contracts;

namespace Reeve.Infrastructure.Secrets;

public sealed class SecretProviderHealthSnapshot
{
    private readonly ConcurrentDictionary<string, Entry> entries = new(StringComparer.Ordinal);

    public Entry? Get(string providerId) => entries.TryGetValue(providerId, out var entry) ? entry : null;

    public IReadOnlyList<KeyValuePair<string, Entry>> All() => entries.ToArray();

    public void Set(string providerId, string status, string? reason, DateTimeOffset checkedAt)
    {
        var replacement = new Entry(status, status == SecretProviderHealthStatuses.Degraded ? reason : null, checkedAt);
        entries.AddOrUpdate(providerId, replacement, (_, current) =>
            checkedAt < current.CheckedAt ? current : replacement);
    }

    public sealed record Entry(string Status, string? Reason, DateTimeOffset CheckedAt);
}
