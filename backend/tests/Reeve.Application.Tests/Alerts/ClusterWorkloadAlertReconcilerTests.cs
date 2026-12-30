using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Workloads;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Tests.Shared;

namespace Reeve.Application.Tests.Alerts;

public sealed class ClusterWorkloadAlertReconcilerTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 9, 12, 0, 0, TimeSpan.Zero);
    private readonly List<ActiveRetainedVolume> retainedVolumes = [];
    private readonly List<OpenAlertRef> openAlerts = [];
    private bool deploymentsLoaded = true;
    private bool alertsLoaded = true;
    private readonly IAlertRegistry alerts = Substitute.For<IAlertRegistry>();
    private readonly ISystemClock clock = Substitute.For<ISystemClock>();

    public ClusterWorkloadAlertReconcilerTests()
    {
        clock.UtcNow.Returns(Now);
    }

    [Fact]
    public async Task An_active_retained_volume_raises_a_warning_alert_keyed_by_its_id()
    {
        var volume = Volume();
        retainedVolumes.Add(volume);

        await Reconcile().ReconcileAsync();

        var request = await Raised("workload.volumes_awaiting_decision");
        request.Fingerprint.Parameters.Should().Contain(new KeyValuePair<string, string>("volumeId", volume.Id.ToString("D")));
        request.Severity.Should().Be(IssueSeverity.Warning);
        request.Payload.Message.Should().Contain("retained-state");
    }

    [Theory]
    [InlineData("Retained volume 'retained-state' is detached and awaits a decision.", 0)]
    [InlineData("Retained volume 'state' is detached and awaits a decision.", 1)]
    public async Task A_standing_volume_alert_is_raised_again_only_when_it_says_something_else(string standing, int raises)
    {
        retainedVolumes.Add(Volume());
        var fingerprint = VolumeAlert(Volume().Id);
        openAlerts.Add(new OpenAlertRef(fingerprint.Hash, fingerprint.Kind, fingerprint.Parameters, null, standing));

        await Reconcile().ReconcileAsync();

        await alerts.Received(raises).RaiseAsync(Arg.Any<AlertRaiseRequest>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
        await alerts.DidNotReceiveWithAnyArgs().ClearAsync(default!, default);
    }

    [Fact]
    public async Task A_volume_claimed_by_a_restore_is_not_awaiting_a_decision()
    {
        retainedVolumes.Add(Volume() with { ClaimedByWorkloadInstanceId = Guid.NewGuid() });

        await Reconcile().ReconcileAsync();

        await alerts.DidNotReceive().RaiseAsync(Arg.Is<AlertRaiseRequest>(request => request.Fingerprint.Kind == "workload.volumes_awaiting_decision"),
            Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_volume_alert_clears_when_the_volume_leaves_the_active_list()
    {
        var fingerprint = VolumeAlert(Volume().Id);
        openAlerts.Add(new OpenAlertRef(fingerprint.Hash, fingerprint.Kind, fingerprint.Parameters, null));

        await Reconcile().ReconcileAsync();

        await alerts.Received(1).ClearAsync(fingerprint.Hash, Now, cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_open_alert_of_the_withdrawn_roll_kind_is_cleared_whatever_its_metadata_says()
    {
        openAlerts.Add(new OpenAlertRef("roll-row", "plugin.roll_incomplete", new Dictionary<string, string>(), "not-json"));

        await Reconcile().ReconcileAsync();

        await alerts.Received(1).ClearAsync("roll-row", Now, cancellationToken: Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task A_pass_over_a_view_that_is_not_loaded_raises_and_clears_nothing(bool deployments, bool open)
    {
        (deploymentsLoaded, alertsLoaded) = (deployments, open);
        retainedVolumes.Add(Volume());
        var stale = VolumeAlert(Guid.NewGuid());
        openAlerts.Add(new OpenAlertRef(stale.Hash, stale.Kind, stale.Parameters, null));

        await Reconcile().ReconcileAsync();

        alerts.ReceivedCalls().Should().BeEmpty();
    }

    private static ActiveRetainedVolume Volume() =>
        new(Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"), "state", "retained-state", null);

    private static AlertFingerprint VolumeAlert(Guid volumeId) => AlertFingerprint.Create(
        AlertKindCatalog.All["workload.volumes_awaiting_decision"], new Dictionary<string, string?> { ["volumeId"] = volumeId.ToString("D") });

    private ClusterWorkloadAlertReconciler Reconcile() => new(
        new ComputedConfigView<DeploymentState>(() => deploymentsLoaded ? DeploymentStates.Of(retainedVolumes: retainedVolumes) : null),
        alerts,
        new ComputedConfigView<OpenAlertState>(() => alertsLoaded ? AlertStates.Open(openAlerts) : null),
        clock,
        NullLogger<ClusterWorkloadAlertReconciler>.Instance);

    private async Task<AlertRaiseRequest> Raised(string kind)
    {
        await alerts.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(request => request.Fingerprint.Kind == kind),
            Arg.Any<int>(), Arg.Any<CancellationToken>());
        return alerts.ReceivedCalls().Select(call => call.GetArguments()[0]).OfType<AlertRaiseRequest>()
            .Single(request => request.Fingerprint.Kind == kind);
    }
}
