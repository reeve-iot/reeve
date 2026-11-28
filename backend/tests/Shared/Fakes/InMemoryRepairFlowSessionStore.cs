using System.Collections.Concurrent;
using Reeve.Application.Abstractions;
using Reeve.Application.Repairs;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.Workloads.Abstractions;

namespace Reeve.Tests.Shared.Fakes;

public sealed class InMemoryRepairFlowSessionStore(ISystemClock clock) : IRepairFlowSessionStore
{
    private readonly ConcurrentDictionary<string, RepairFlowSession> sessions = new(StringComparer.Ordinal);

    public Task<RepairFlowSession?> GetAsync(string flowId, CancellationToken cancellationToken)
    {
        EvictExpired();
        return Task.FromResult(sessions.TryGetValue(flowId, out var session) ? session : null);
    }

    public Task CreateAsync(RepairFlowSession session, CancellationToken cancellationToken)
    {
        EvictExpired();
        if (!sessions.TryAdd(session.FlowId, session))
        {
            throw new InvalidOperationException($"A repair-flow session '{session.FlowId}' is already stored.");
        }

        return Task.CompletedTask;
    }

    public Task SetAsync(RepairFlowSession session, ReplicaProcess owner, CancellationToken cancellationToken)
    {
        EvictExpired();
        while (true)
        {
            if (!sessions.TryGetValue(session.FlowId, out var stored))
            {
                throw new RepairFlowNotFoundException(session.FlowId);
            }

            if (stored.Owner != owner)
            {
                throw new FlowOwnerLostException(session.FlowId);
            }

            if (sessions.TryUpdate(session.FlowId, session with { Owner = owner }, stored))
            {
                return Task.CompletedTask;
            }
        }
    }

    public Task<FlowOwnerChange> ChangeOwnerAsync(
        string flowId, ReplicaProcess? from, ReplicaProcess to, CancellationToken cancellationToken)
    {
        EvictExpired();
        while (sessions.TryGetValue(flowId, out var session))
        {
            if (session.Owner == to)
                return Task.FromResult(FlowOwnerChange.Changed);
            if (session.Owner != from)
                return Task.FromResult(FlowOwnerChange.OwnedByAnother);
            if (sessions.TryUpdate(flowId, session with { Owner = to }, session))
                return Task.FromResult(FlowOwnerChange.Changed);
        }

        return Task.FromResult(FlowOwnerChange.Gone);
    }

    public Task RemoveAsOwnerAsync(string flowId, ReplicaProcess owner, CancellationToken cancellationToken)
    {
        while (sessions.TryGetValue(flowId, out var stored))
        {
            if (stored.Owner != owner)
            {
                throw new FlowOwnerLostException(flowId);
            }

            if (sessions.TryRemove(new KeyValuePair<string, RepairFlowSession>(flowId, stored)))
            {
                break;
            }
        }

        return Task.CompletedTask;
    }

    public Task RemoveAsync(string flowId, CancellationToken cancellationToken)
    {
        sessions.TryRemove(flowId, out _);
        return Task.CompletedTask;
    }

    private void EvictExpired()
    {
        var cutoff = clock.UtcNow - RedisRepairFlowSessionStore.SessionTtl;
        foreach (var kvp in sessions)
        {
            if (kvp.Value.LastTouchedAtUtc < cutoff)
            {
                sessions.TryRemove(kvp.Key, out _);
            }
        }
    }
}
