using System;
using System.Collections.Generic;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Tests.Shared;

internal sealed class FakeBackendReplicas : IBackendReplicas
{
    private IReadOnlyList<ReplicaInfo> active;

    public FakeBackendReplicas(string replicaId = "replica-1", DateTimeOffset? startedAt = null)
    {
        Self = new ReplicaInfo(replicaId, "test", "127.0.0.1", startedAt ?? DateTimeOffset.UnixEpoch);
        active = [Self];
    }

    public event Action? Changed;

    public ReplicaInfo Self { get; }

    public IReadOnlyList<ReplicaInfo> Active
    {
        get => active;
        set
        {
            active = value;
            Changed?.Invoke();
        }
    }
}
