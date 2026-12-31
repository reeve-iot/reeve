using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using Orleans.Runtime;

namespace Reeve.Infrastructure.BackendCluster;

internal sealed partial class BackendReplicas(BackendSiloName self, ILogger<BackendReplicas> logger) : IBackendReplicas
{
    private static readonly DateTimeOffset GenerationEpoch = new(2022, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private volatile View view = new(
        new ReplicaInfo(self.ReplicaId, self.Build, string.Empty, TimeProvider.System.GetUtcNow()),
        null,
        ImmutableDictionary<SiloAddress, ReplicaInfo>.Empty);

    public event Action? Changed;

    public ReplicaInfo Self => view.Self;

    public IReadOnlyList<ReplicaInfo> Active => view.Active;

    public SiloAddress? Own => view.Own;

    public IEnumerable<SiloAddress> OtherSilos => view.Others.Keys;

    public SiloAddress? AddressOf(string replicaId) => view.AddressOf(replicaId);

    public void Identify(SiloAddress own) => view = new View(Describe(own, self), own, view.Others);

    public Task FollowAsync(SiloAddress own, IClusterMembershipService membership, CancellationToken cancellationToken)
    {
        Identify(own);
        Apply(own, membership.CurrentSnapshot);
        return FollowUpdatesAsync(own, membership, cancellationToken);
    }

    private async Task FollowUpdatesAsync(SiloAddress own, IClusterMembershipService membership, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var snapshot in membership.MembershipUpdates.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                Apply(own, snapshot);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private void Apply(SiloAddress own, ClusterMembershipSnapshot snapshot)
    {
        var others = ActiveOthers(own, snapshot);
        if (others.Keys.ToHashSet().SetEquals(view.Others.Keys))
        {
            return;
        }

        view = new View(view.Self, own, others);
        RaiseChanged();
    }

    private void RaiseChanged()
    {
        foreach (var handler in Changed?.GetInvocationList().Cast<Action>() ?? [])
        {
            try
            {
                handler();
            }
            catch (Exception exception)
            {
                LogHandlerFailed(logger, exception);
            }
        }
    }

    private static ImmutableDictionary<SiloAddress, ReplicaInfo> ActiveOthers(SiloAddress own, ClusterMembershipSnapshot snapshot) =>
        (from member in snapshot.Members.Values
         where member.Status == SiloStatus.Active && !member.SiloAddress.Equals(own)
         let name = BackendSiloName.Parse(member.Name)
         where name is not null
         select KeyValuePair.Create(member.SiloAddress, Describe(member.SiloAddress, name)))
        .ToImmutableDictionary();

    private static ReplicaInfo Describe(SiloAddress silo, BackendSiloName name) =>
        new(name.ReplicaId, name.Build, silo.Endpoint.Address.ToString(), GenerationEpoch.AddSeconds(silo.Generation));

    [LoggerMessage(Level = LogLevel.Warning, Message = "A handler of a change of the active replicas failed.")]
    private static partial void LogHandlerFailed(ILogger logger, Exception exception);

    private sealed record View(ReplicaInfo Self, SiloAddress? Own, ImmutableDictionary<SiloAddress, ReplicaInfo> Others)
    {
        public IReadOnlyList<ReplicaInfo> Active { get; } = [Self, .. Others.Values];

        public SiloAddress? AddressOf(string replicaId) =>
            Others.Where(other => other.Value.ReplicaId == replicaId)
                .Select(other => other.Key)
                .Concat(Own is not null && Self.ReplicaId == replicaId ? [Own] : [])
                .MaxBy(silo => silo.Generation);
    }
}
