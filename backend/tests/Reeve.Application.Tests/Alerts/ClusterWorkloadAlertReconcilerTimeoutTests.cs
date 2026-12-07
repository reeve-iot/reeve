using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Bootstrap;
using Reeve.Application.Workloads;
using Reeve.Domain.Alerts;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Update;
using Xunit;

namespace Reeve.Application.Tests.Alerts;

public sealed class ClusterWorkloadAlertReconcilerTimeoutTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 12, 12, 0, 0, TimeSpan.Zero);

    private readonly IReplicaBootStateStore bootState = Substitute.For<IReplicaBootStateStore>();
    private readonly IRetainedVolumeService volumes = Substitute.For<IRetainedVolumeService>();
    private readonly IAlertRegistry alerts = Substitute.For<IAlertRegistry>();
    private readonly IOpenAlertReader openAlerts = Substitute.For<IOpenAlertReader>();

    private ClusterWorkloadAlertReconciler Reconciler()
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        return new ClusterWorkloadAlertReconciler(bootState, volumes, alerts, openAlerts, Substitute.For<IWorkloadUpdateReadService>(),
            Substitute.For<IPluginRollAlertClearer>(), clock, NullLogger<ClusterWorkloadAlertReconciler>.Instance);
    }

    [Fact]
    public async Task A_timed_out_read_of_the_source_state_skips_the_pass_without_ending_the_caller()
    {
        bootState.ReadAllAsync(default).ReturnsForAnyArgs(Task.FromException<IReadOnlyList<ReplicaBootStateRow>>(new TaskCanceledException("timed out")));

        var pass = () => Reconciler().ReconcileAsync(CancellationToken.None);

        await pass.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_clear_that_times_out_leaves_the_other_stale_alerts_cleared()
    {
        bootState.ReadAllAsync(default).ReturnsForAnyArgs(Task.FromResult<IReadOnlyList<ReplicaBootStateRow>>([]));
        volumes.ListActiveAsync(default).ReturnsForAnyArgs(Array.Empty<RetainedVolume>());
        var first = AlertFingerprint.Create(AlertKindCatalog.All["cluster.boot_failing"], new Dictionary<string, string?> { ["replica"] = "reeve-1" });
        var second = AlertFingerprint.Create(AlertKindCatalog.All["cluster.boot_failing"], new Dictionary<string, string?> { ["replica"] = "reeve-2" });
        openAlerts.ListOpenAsync(default!, default).ReturnsForAnyArgs(Task.FromResult<IReadOnlyList<OpenAlertRef>>(
            [new OpenAlertRef(first.Hash, first.Kind, first.Parameters, null), new OpenAlertRef(second.Hash, second.Kind, second.Parameters, null)]));
        alerts.ClearAsync(first.Hash, Arg.Any<DateTimeOffset>(), cancellationToken: Arg.Any<CancellationToken>()).Returns<Task<bool>>(_ => throw new TaskCanceledException("timed out"));
        alerts.ClearAsync(second.Hash, Arg.Any<DateTimeOffset>(), cancellationToken: Arg.Any<CancellationToken>()).Returns(true);

        await Reconciler().ReconcileAsync(CancellationToken.None);

        await alerts.Received(1).ClearAsync(second.Hash, Arg.Any<DateTimeOffset>(), cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_stop_still_propagates()
    {
        bootState.ReadAllAsync(default).ReturnsForAnyArgs(Task.FromException<IReadOnlyList<ReplicaBootStateRow>>(new OperationCanceledException()));
        using var stop = new CancellationTokenSource();
        await stop.CancelAsync();

        var pass = () => Reconciler().ReconcileAsync(stop.Token);

        await pass.Should().ThrowAsync<OperationCanceledException>();
    }
}
