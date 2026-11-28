using System.Collections.Concurrent;
using System.Data.Common;
using Reeve.Cluster;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

internal sealed class RecordingChangeLog : IChangeLog
{
    private readonly ConcurrentQueue<ChangeEntry> entries = new();

    public Task<long> AppendAsync(DbTransaction transaction, IReadOnlyCollection<ChangeEntry> appended, CancellationToken cancellationToken = default)
    {
        foreach (var entry in appended) entries.Enqueue(entry);
        return Task.FromResult(0L);
    }

    public bool CarriesKeyless(string aggregateType) =>
        entries.Any(entry => entry.AggregateType == aggregateType && entry.AggregateKey is null);

    public bool Carries(string aggregateType, Guid key) =>
        entries.Any(entry => entry.AggregateType == aggregateType && entry.AggregateKey == key.ToString());
}
