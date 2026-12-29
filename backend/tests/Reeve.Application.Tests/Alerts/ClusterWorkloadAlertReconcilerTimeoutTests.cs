using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Workloads;
using Reeve.Domain.Alerts;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Application.Tests.Alerts;

public sealed class ClusterWorkloadAlertReconcilerTimeoutTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 12, 12, 0, 0, TimeSpan.Zero);

    private readonly IAlertRegistry alerts = Substitute.For<IAlertRegistry>();
    private readonly List<OpenAlertRef> openAlerts = [];

    private ClusterWorkloadAlertReconciler Reconciler()
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        return new ClusterWorkloadAlertReconciler(
            new FakeConfigView<DeploymentState>(DeploymentStates.Of()), alerts,
            new ComputedConfigView<OpenAlertState>(() => AlertStates.Open(openAlerts)), clock,
            NullLogger<ClusterWorkloadAlertReconciler>.Instance);
    }

    [Fact]
    public async Task A_clear_that_times_out_leaves_the_other_stale_alerts_cleared()
    {
        var first = AlertFingerprint.Create(AlertKindCatalog.All["workload.volumes_awaiting_decision"], new Dictionary<string, string?> { ["volumeId"] = "volume-1" });
        var second = AlertFingerprint.Create(AlertKindCatalog.All["workload.volumes_awaiting_decision"], new Dictionary<string, string?> { ["volumeId"] = "volume-2" });
        openAlerts.Add(new OpenAlertRef(first.Hash, first.Kind, first.Parameters, null));
        openAlerts.Add(new OpenAlertRef(second.Hash, second.Kind, second.Parameters, null));
        alerts.ClearAsync(first.Hash, Arg.Any<DateTimeOffset>(), cancellationToken: Arg.Any<CancellationToken>()).Returns<Task<bool>>(_ => throw new TaskCanceledException("timed out"));
        alerts.ClearAsync(second.Hash, Arg.Any<DateTimeOffset>(), cancellationToken: Arg.Any<CancellationToken>()).Returns(true);

        await Reconciler().ReconcileAsync(CancellationToken.None);

        await alerts.Received(1).ClearAsync(second.Hash, Arg.Any<DateTimeOffset>(), cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_stop_still_propagates()
    {
        var stale = AlertFingerprint.Create(AlertKindCatalog.All["workload.volumes_awaiting_decision"], new Dictionary<string, string?> { ["volumeId"] = "volume-1" });
        openAlerts.Add(new OpenAlertRef(stale.Hash, stale.Kind, stale.Parameters, null));
        alerts.ClearAsync(stale.Hash, Arg.Any<DateTimeOffset>(), cancellationToken: Arg.Any<CancellationToken>())
            .Returns<Task<bool>>(_ => throw new OperationCanceledException());
        using var stop = new CancellationTokenSource();
        await stop.CancelAsync();

        var pass = () => Reconciler().ReconcileAsync(stop.Token);

        await pass.Should().ThrowAsync<OperationCanceledException>();
    }
}
