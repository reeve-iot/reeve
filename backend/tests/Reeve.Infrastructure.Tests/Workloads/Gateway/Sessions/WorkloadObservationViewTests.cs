using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Generations;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Sessions;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Sessions;

public sealed class WorkloadObservationViewTests
{
    private static readonly Guid PluginInstance = Guid.NewGuid();
    private static readonly Guid Workload = Guid.NewGuid();

    private readonly IWorkloadSessionRegistry _sessions = Substitute.For<IWorkloadSessionRegistry>();
    private readonly WorkloadObservationView _view;

    public WorkloadObservationViewTests()
    {
        var workloads = Substitute.For<IWorkloadInstanceRepository>();
        workloads.ListByPluginInstanceAsync(PluginInstance, Arg.Any<CancellationToken>())
            .Returns([WorkloadInstance.Create(Workload, PluginInstance, "matter", "bridge", DateTimeOffset.UnixEpoch)]);
        _view = new WorkloadObservationView(PluginInstance, Substitute.For<IConfigView<DeploymentState>>(), workloads, _sessions);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_session_on_any_replica_makes_the_view_local_and_complete(bool here)
    {
        SessionIs(Workload, here ? new AdapterSessionLocation.Here() : new AdapterSessionLocation.At("replica-peer"));

        AssertLive(await _view.GetFreshnessAsync(Workload));
        AssertLive(await _view.CatchUpAsync(Workload, TimeSpan.FromMinutes(1)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Without_a_known_session_the_view_is_unavailable(bool everyReplicaAnswered)
    {
        SessionIs(Workload, everyReplicaAnswered ? new AdapterSessionLocation.Nowhere() : new AdapterSessionLocation.NotKnownYet());

        AssertUnavailable(await _view.GetFreshnessAsync(Workload));
        AssertUnavailable(await _view.CatchUpAsync(Workload, TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public async Task The_workload_of_another_plugin_is_unavailable_although_its_session_is_live()
    {
        var foreign = Guid.NewGuid();
        SessionIs(foreign, new AdapterSessionLocation.Here());

        AssertUnavailable(await _view.GetFreshnessAsync(foreign));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_workload_held_in_memory_is_judged_without_the_database(bool own)
    {
        var stored = Substitute.For<IWorkloadInstanceRepository>();
        var deployments = Substitute.For<IConfigView<DeploymentState>>();
        deployments.TryGet().Returns(new DeploymentState(
            [], [new DeployedWorkload(
                Workload, own ? PluginInstance : Guid.NewGuid(), "matter", "bridge", WorkloadInstanceState.Running, null, null, DateTimeOffset.UnixEpoch)],
            [], [], []));
        SessionIs(Workload, new AdapterSessionLocation.Here());

        var freshness = await new WorkloadObservationView(PluginInstance, deployments, stored, _sessions).GetFreshnessAsync(Workload);

        freshness.Availability.Should().Be(own ? ObservationAvailability.Local : ObservationAvailability.Unavailable);
        await stored.DidNotReceiveWithAnyArgs().ListByPluginInstanceAsync(default, default);
    }

    [Fact]
    public async Task A_requested_checkpoint_is_accepted_and_reaches_no_session()
    {
        await _view.RequestCheckpointAsync(Workload);

        _sessions.ReceivedCalls().Should().BeEmpty();
    }

    private void SessionIs(Guid workload, AdapterSessionLocation location) =>
        _sessions.LocateAsync(workload, Arg.Any<CancellationToken>()).Returns(location);

    private static void AssertLive(ObservationFreshness freshness)
    {
        freshness.Availability.Should().Be(ObservationAvailability.Local);
        freshness.Complete.Should().BeTrue();
    }

    private static void AssertUnavailable(ObservationFreshness freshness)
    {
        freshness.Availability.Should().Be(ObservationAvailability.Unavailable);
        freshness.Complete.Should().BeFalse();
    }
}
