using AwesomeAssertions;
using NSubstitute;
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
        _view = new WorkloadObservationView(PluginInstance, workloads, _sessions);
    }

    [Theory]
    [InlineData(WorkloadSessionLocality.Local)]
    [InlineData(WorkloadSessionLocality.Remote)]
    public async Task A_session_on_any_replica_makes_the_view_local_and_complete(WorkloadSessionLocality locality)
    {
        SessionIs(Workload, locality);

        AssertLive(await _view.GetFreshnessAsync(Workload));
        AssertLive(await _view.CatchUpAsync(Workload, TimeSpan.FromMinutes(1)));
    }

    [Theory]
    [InlineData(WorkloadSessionLocality.NoSession)]
    [InlineData(WorkloadSessionLocality.Unknown)]
    public async Task Without_a_known_session_the_view_is_unavailable(WorkloadSessionLocality locality)
    {
        SessionIs(Workload, locality);

        AssertUnavailable(await _view.GetFreshnessAsync(Workload));
        AssertUnavailable(await _view.CatchUpAsync(Workload, TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public async Task The_workload_of_another_plugin_is_unavailable_although_its_session_is_live()
    {
        var foreign = Guid.NewGuid();
        SessionIs(foreign, WorkloadSessionLocality.Local);

        AssertUnavailable(await _view.GetFreshnessAsync(foreign));
    }

    [Fact]
    public async Task A_requested_checkpoint_is_accepted_and_reaches_no_session()
    {
        await _view.RequestCheckpointAsync(Workload);

        _sessions.ReceivedCalls().Should().BeEmpty();
    }

    private void SessionIs(Guid workload, WorkloadSessionLocality locality) =>
        _sessions.GetLocalityAsync(workload, Arg.Any<CancellationToken>()).Returns(locality);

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
