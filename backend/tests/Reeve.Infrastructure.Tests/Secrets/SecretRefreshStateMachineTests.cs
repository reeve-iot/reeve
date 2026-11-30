using AwesomeAssertions;
using Reeve.Infrastructure.Secrets;

namespace Reeve.Infrastructure.Tests.Secrets;

public sealed class SecretRefreshStateMachineTests
{
    public static TheoryData<SecretRefreshEvent, SecretRefreshRole, SecretRefreshReadSet, bool, bool, bool> Cases => new()
    {
        { SecretRefreshEvent.IntervalTick, SecretRefreshRole.Leader, SecretRefreshReadSet.DatabaseReferences, true, false, true },
        { SecretRefreshEvent.IntervalTick, SecretRefreshRole.Peer, SecretRefreshReadSet.None, false, false, false },
        { SecretRefreshEvent.ExplicitRequest, SecretRefreshRole.Leader, SecretRefreshReadSet.DatabaseReferences, true, false, true },
        { SecretRefreshEvent.ExplicitRequest, SecretRefreshRole.Peer, SecretRefreshReadSet.None, false, true, false },
        { SecretRefreshEvent.RequestReceived, SecretRefreshRole.Leader, SecretRefreshReadSet.DatabaseReferences, true, false, true },
        { SecretRefreshEvent.RequestReceived, SecretRefreshRole.Peer, SecretRefreshReadSet.None, false, false, false },
        { SecretRefreshEvent.CandidatesReceived, SecretRefreshRole.Leader, SecretRefreshReadSet.None, false, false, false },
        { SecretRefreshEvent.CandidatesReceived, SecretRefreshRole.Peer, SecretRefreshReadSet.HeldCandidates, true, false, false },
        { SecretRefreshEvent.BusReconcile, SecretRefreshRole.Leader, SecretRefreshReadSet.LocalCache, true, false, false },
        { SecretRefreshEvent.BusReconcile, SecretRefreshRole.Peer, SecretRefreshReadSet.LocalCache, true, false, false },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Each_event_and_replica_role_selects_provider_reads_restarts_and_bus_publications(
        SecretRefreshEvent refreshEvent, SecretRefreshRole role, SecretRefreshReadSet reads,
        bool restarts, bool publishesRequest, bool publishesCandidates)
    {
        var action = SecretRefreshStateMachine.Decide(refreshEvent, role);

        action.Reads.Should().Be(reads);
        action.RestartsChangedLocalInstances.Should().Be(restarts);
        action.PublishesRequest.Should().Be(publishesRequest);
        action.PublishesCandidates.Should().Be(publishesCandidates);
    }
}
