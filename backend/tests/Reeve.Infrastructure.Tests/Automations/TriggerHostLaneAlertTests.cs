using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Repairs;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class TriggerHostLaneAlertTests
{
    private const string OtherPool = "other";

    private readonly InMemoryAlertStore alerts = new();

    [Fact]
    public async Task A_host_lane_failure_that_persists_raises_the_pooled_alert_naming_the_pool_and_the_reason()
    {
        var rig = new TriggerLaneRig(alerts: alerts);
        rig.PoolBecomesSingleCopyHostedHere();
        rig.Pooled.FailStartWith = new InvalidOperationException("the pool refused the arm");
        var automationId = Guid.NewGuid();
        rig.Add(TriggerLaneRig.PooledTypeId, automationId);

        await FailAndPersistAsync(rig);

        var alert = OpenPooled().Should().ContainSingle().Subject;
        alert.Parameters["automationId"].Should().Be(automationId.ToString("D"));
        alert.Parameters["poolId"].Should().Be(TriggerLaneRig.PoolId);
        alert.Payload.Message.Should().Contain("Porch light").And.Contain($"'{TriggerLaneRig.PoolId}'")
            .And.Contain("failed to start: the pool refused the arm");
        OpenLeader().Should().BeEmpty("a host lane failure is the business of the pooled kind alone");
    }

    [Fact]
    public async Task A_withdrawn_type_is_worded_as_not_registered_at_the_pools_host()
    {
        var rig = new TriggerLaneRig(alerts: alerts);
        rig.PoolBecomesSingleCopyHostedHere();
        rig.Add(TriggerLaneRig.UnregisteredPooledTypeId);

        await FailAndPersistAsync(rig);

        OpenPooled().Should().ContainSingle().Which.Payload.Message
            .Should().Contain($"trigger type '{TriggerLaneRig.UnregisteredPooledTypeId}' is not registered at the pool's host (refused or withdrawn; the plugin's fault names why)");
    }

    [Fact]
    public async Task Two_runners_over_one_alert_store_that_host_different_pools_do_not_clear_each_others_alerts()
    {
        var first = new TriggerLaneRig(alerts: alerts);
        var second = new TriggerLaneRig(alerts: alerts, poolId: OtherPool);
        foreach (var rig in new[] { first, second })
        {
            rig.PoolBecomesSingleCopyHostedHere();
            rig.Pooled.FailStartWith = new InvalidOperationException("the pool refused the arm");
            rig.Add(TriggerLaneRig.PooledTypeId);
            await FailAndPersistAsync(rig);
        }

        OpenPooled().Select(alert => alert.Parameters["poolId"]).Should().BeEquivalentTo([TriggerLaneRig.PoolId, OtherPool]);

        await first.ReconcileHostAlertsAsync();
        await second.ReconcileHostAlertsAsync();
        await first.ReconcileHostAlertsAsync();

        OpenPooled().Select(alert => alert.Parameters["poolId"]).Should().BeEquivalentTo([TriggerLaneRig.PoolId, OtherPool]);
    }

    [Fact]
    public async Task A_pool_that_moved_away_has_its_alert_cleared_by_its_new_host_and_left_alone_by_the_old_one()
    {
        var automationId = Guid.NewGuid();
        var oldHost = new TriggerLaneRig(alerts: alerts);
        oldHost.PoolBecomesSingleCopyHostedHere();
        oldHost.Pooled.FailStartWith = new InvalidOperationException("the pool refused the arm");
        oldHost.Add(TriggerLaneRig.PooledTypeId, automationId);
        await FailAndPersistAsync(oldHost);
        OpenPooled().Should().ContainSingle();

        var newHost = new TriggerLaneRig(alerts: alerts);
        newHost.PoolBecomesSingleCopyHostedHere();
        newHost.Add(TriggerLaneRig.PooledTypeId, automationId);
        await newHost.PassAsync(TriggerLoop.EveryReplica);

        oldHost.PoolBecomesSingleCopyHostedElsewhere();
        await oldHost.PassAsync(TriggerLoop.EveryReplica);
        await oldHost.ReconcileHostAlertsAsync();
        OpenPooled().Should().ContainSingle("the old host no longer hosts the pool and leaves its alert alone");

        await newHost.ReconcileHostAlertsAsync();

        OpenPooled().Should().BeEmpty();
    }

    [Fact]
    public async Task A_pooled_alert_that_cannot_be_raised_or_cleared_is_logged_under_the_pooled_kind()
    {
        var log = new RecordingLog<TriggerArmAlerts>();
        var registry = Substitute.For<IAlertRegistry>();
        registry.RaiseAsync(Arg.Any<AlertRaiseRequest>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException(new InvalidOperationException("the store is down")));
        registry.ClearAsync(Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<bool>(new InvalidOperationException("the store is down")));
        var facts = Substitute.For<ITriggerArmAlertFacts>();
        var automationId = Guid.NewGuid();
        facts.ReadAutomationNamesAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, string> { [automationId] = "Porch light" });
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(DateTimeOffset.Parse("2026-10-23T00:00:00Z"));
        var reconciler = new TriggerArmAlerts(facts, registry, alerts, clock, log);
        var failure = new TriggerArmFailure(TriggerArmFailureReason.TimedOut, null, clock.UtcNow);

        (await reconciler.ReconcilePooledAsync(
            [new UnarmedTrigger(Guid.NewGuid(), automationId, "acme.pooled-trigger", failure, true, TriggerLaneRig.PoolId)],
            _ => true, CancellationToken.None)).Should().BeFalse();
        await alerts.RaiseAsync(new AlertRaiseRequest(
            AlertFingerprint.Create(AlertKindCatalog.All[TriggerArmAlerts.PooledKind], new Dictionary<string, string?>
            {
                ["automationId"] = Guid.NewGuid().ToString("D"),
                ["poolId"] = TriggerLaneRig.PoolId,
            }),
            IssueSeverity.Warning, new AlertPayload("open", null, null, null, null), clock.UtcNow));
        (await reconciler.ReconcilePooledAsync([], _ => true, CancellationToken.None)).Should().BeFalse();

        var warnings = log.At(LogLevel.Warning);
        warnings.Should().HaveCount(2);
        warnings.Should().OnlyContain(line => line.Contains(TriggerArmAlerts.PooledKind));
        warnings.Should().NotContain(line => line.Contains(TriggerArmAlerts.Kind + " "));
    }

    [Fact]
    public async Task A_feed_driven_failure_still_raises_the_unarmed_alert_at_the_holder_of_the_trigger_host()
    {
        var rig = new TriggerLaneRig(alerts: alerts);
        rig.Feed.FailStartWith = new InvalidOperationException("the feed refused");
        var automationId = Guid.NewGuid();
        rig.Add(TriggerLaneRig.FeedTypeId, automationId);

        await rig.PassAsync(TriggerLoop.EveryReplica);
        await rig.ReconcileLeaderAlertsAsync();
        rig.AgeFailures();
        await rig.PassAsync(TriggerLoop.EveryReplica);
        await rig.ReconcileLeaderAlertsAsync();

        OpenLeader().Should().ContainSingle().Which.Parameters["automationId"].Should().Be(automationId.ToString("D"));
        OpenPooled().Should().BeEmpty();
    }

    [Fact]
    public async Task An_unclustered_backend_never_lists_the_pooled_kind()
    {
        var reads = 0;
        alerts.AfterOpenRead = () => Interlocked.Increment(ref reads);
        var rig = new TriggerLaneRig(clustered: false, alerts: alerts);
        rig.Add(TriggerLaneRig.PooledTypeId);

        await rig.PassAsync(TriggerLoop.EveryReplica);
        await rig.ReconcileHostAlertsAsync();
        await rig.ReconcileHostAlertsAsync();

        Volatile.Read(ref reads).Should().Be(0);
    }

    [Fact]
    public async Task The_every_replica_loop_reconciles_the_pooled_kind_on_a_clustered_backend()
    {
        var listed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        alerts.AfterOpenRead = () => listed.TrySetResult();
        var rig = new TriggerLaneRig(alerts: alerts);
        rig.PoolBecomesSingleCopyHostedHere();
        using var stop = new CancellationTokenSource();

        var loop = Task.Run(() => rig.Runner.RunSyncLoopAsync(TriggerLoop.EveryReplica, TimeSpan.FromHours(1), stop.Token));
        await listed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await stop.CancelAsync();
        await loop.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static async Task FailAndPersistAsync(TriggerLaneRig rig)
    {
        await rig.PassAsync(TriggerLoop.EveryReplica);
        await rig.ReconcileHostAlertsAsync();
        rig.AgeFailures();
        await rig.PassAsync(TriggerLoop.EveryReplica);
        await rig.ReconcileHostAlertsAsync();
    }

    private List<AlertRecord> OpenPooled() => Open(TriggerArmAlerts.PooledKind);

    private List<AlertRecord> OpenLeader() => Open(TriggerArmAlerts.Kind);

    private List<AlertRecord> Open(string kind) =>
        alerts.Rows.Where(row => row.Kind == kind && row.State == AlertState.Open).ToList();
}
