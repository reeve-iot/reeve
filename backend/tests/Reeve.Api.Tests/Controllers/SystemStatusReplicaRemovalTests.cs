using System.Security.Claims;
using System.Text.Json;
using Reeve.Infrastructure.Configuration.Managed;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Api.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Auditing;
using Reeve.Application.Bootstrap;
using Reeve.Application.ReplicaStatus;
using Reeve.Application.Versioning;
using Reeve.Application.Workloads;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.ReplicaStatus;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Secrets;
using Reeve.Infrastructure.Workloads.Gateway;

namespace Reeve.Api.Tests.Controllers;

public sealed class SystemStatusReplicaRemovalTests
{
    private static readonly Guid UserId = Guid.Parse("5fc2b5cf-cbda-44ae-8b7d-e23b57b169c0");

    [Fact]
    public async Task Removal_refuses_a_live_remote_replica_without_deleting_its_boot_row()
    {
        var bootState = Substitute.For<IReplicaBootStateStore>();
        var controller = CreateController(bootState, [LiveMember("remote")], recoveryId: "self");

        var result = await controller.RemoveReplica("remote", CancellationToken.None);

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        await bootState.DidNotReceive().RemoveIfUnchangedAsync(Arg.Any<ReplicaBootStateRow>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Removal_allows_a_stopped_id_outside_a_multi_member_live_set()
    {
        var bootState = Substitute.For<IReplicaBootStateStore>();
        var row = new ReplicaBootStateRow("stopped-node", 0, DateTimeOffset.UtcNow, null, null);
        bootState.ReadAllAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<ReplicaBootStateRow>>([row]));
        bootState.RemoveIfUnchangedAsync(row, Arg.Any<CancellationToken>()).Returns(true);
        var controller = CreateController(bootState, [LiveMember("self"), LiveMember("peer-a"), LiveMember("peer-b")], recoveryId: "self");

        var result = await controller.RemoveReplica("stopped-node", CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
        await bootState.Received(1).RemoveIfUnchangedAsync(row, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Removal_refuses_a_live_replica_among_several_live_members()
    {
        var bootState = Substitute.For<IReplicaBootStateStore>();
        var row = new ReplicaBootStateRow("peer-a", 0, DateTimeOffset.UtcNow, null, null);
        bootState.ReadAllAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<ReplicaBootStateRow>>([row]));
        bootState.RemoveIfUnchangedAsync(row, Arg.Any<CancellationToken>()).Returns(true);
        var controller = CreateController(bootState, [LiveMember("self"), LiveMember("peer-a"), LiveMember("peer-b")], recoveryId: "self");

        var result = await controller.RemoveReplica("peer-a", CancellationToken.None);

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        await bootState.DidNotReceive().RemoveIfUnchangedAsync(Arg.Any<ReplicaBootStateRow>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Removal_refuses_a_replica_whose_boot_failed_moments_ago()
    {
        var bootState = Substitute.For<IReplicaBootStateStore>();
        var row = new ReplicaBootStateRow("crash-looping", 3, null, DateTimeOffset.UtcNow.AddSeconds(-30), "boom");
        bootState.ReadAllAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<ReplicaBootStateRow>>([row]));
        bootState.RemoveIfUnchangedAsync(row, Arg.Any<CancellationToken>()).Returns(true);
        var controller = CreateController(bootState, [LiveMember("self")], recoveryId: "self");

        var result = await controller.RemoveReplica("crash-looping", CancellationToken.None);

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        await bootState.DidNotReceive().RemoveIfUnchangedAsync(Arg.Any<ReplicaBootStateRow>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Removal_allows_a_replica_whose_failures_are_old()
    {
        var bootState = Substitute.For<IReplicaBootStateStore>();
        var row = new ReplicaBootStateRow("long-gone", 3, null, DateTimeOffset.UtcNow.AddHours(-1), "boom");
        bootState.ReadAllAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<ReplicaBootStateRow>>([row]));
        bootState.RemoveIfUnchangedAsync(row, Arg.Any<CancellationToken>()).Returns(true);
        var controller = CreateController(bootState, [LiveMember("self")], recoveryId: "self");

        var result = await controller.RemoveReplica("long-gone", CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
        await bootState.Received(1).RemoveIfUnchangedAsync(row, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Removal_reports_conflict_when_the_boot_row_changed_after_it_was_read()
    {
        var bootState = Substitute.For<IReplicaBootStateStore>();
        var row = new ReplicaBootStateRow("changed-node", 0, DateTimeOffset.UtcNow, null, null);
        bootState.ReadAllAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<ReplicaBootStateRow>>([row]));
        bootState.RemoveIfUnchangedAsync(row, Arg.Any<CancellationToken>()).Returns(false);
        var controller = CreateController(bootState, [LiveMember("self")], recoveryId: "self");

        var result = await controller.RemoveReplica("changed-node", CancellationToken.None);

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status409Conflict);
    }

    [Fact]
    public async Task Cluster_box_is_unavailable_when_known_replica_ids_cannot_be_read()
    {
        var bootState = Substitute.For<IReplicaBootStateStore>();
        bootState.ReadAllAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<ReplicaBootStateRow>>([]));
        var known = Substitute.For<IReplicaRosterReader>();
        known.ReadAsync(Arg.Any<CancellationToken>())
            .Returns<Task<ReplicaRoster>>(_ => throw new InvalidOperationException("database unavailable"));
        var controller = CreateController(bootState, [], "self", roster: known);

        var (box, _) = await controller.ReadClusterAsync(new AlertViewer(UserId, new HashSet<string>()), CancellationToken.None);

        box.State.Should().Be("Unavailable");
    }

    private const string Feature = "snapshot-test";

    private static readonly string ShaX = new('a', 64);

    private static readonly string ShaY = new('b', 64);

    private static ReplicaStatusReport Declaring(string replicaId, string sha) =>
        ReportOf(replicaId) with { DeclaredSnapshots = [new DeclaredSnapshotStatus(Feature, sha, null, [])] };

    [Fact]
    public async Task The_declaration_shown_for_a_feature_counts_the_running_replicas_and_not_those_that_are_draining()
    {
        var reports = new Dictionary<string, ReplicaStatusReport>
        {
            ["r1"] = Declaring("r1", ShaX),
            ["r2"] = Declaring("r2", ShaY),
            ["d1"] = Declaring("d1", ShaY),
            ["d2"] = Declaring("d2", ShaY),
        };
        var status = Substitute.For<Reeve.Application.Configuration.Snapshots.IAppliedSnapshotStatusReader>();
        status.ReadAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<Reeve.Application.Configuration.Snapshots.AppliedSnapshotFeatureStatus>>([]));
        var controller = CreateController(BootRows(Stopped("d1"), Stopped("d2")), ["r1", "r2"], "r1", reportStore: reports, snapshotStatus: status);

        var shown = await controller.ReadAppliedSnapshotsAsync(CancellationToken.None);

        shown.Should().ContainSingle().Which.DeclaredSha.Should().Be(ShaX, "the running replicas split evenly and the smaller SHA wins, whatever the draining ones report");
    }

    [Fact]
    public async Task The_declaration_shown_for_a_feature_is_the_one_most_running_replicas_report()
    {
        var reports = new Dictionary<string, ReplicaStatusReport>
        {
            ["r1"] = Declaring("r1", ShaX),
            ["r2"] = Declaring("r2", ShaY),
            ["r3"] = Declaring("r3", ShaY),
        };
        var status = Substitute.For<Reeve.Application.Configuration.Snapshots.IAppliedSnapshotStatusReader>();
        status.ReadAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<Reeve.Application.Configuration.Snapshots.AppliedSnapshotFeatureStatus>>([]));
        var controller = CreateController(BootRows(), ["r1", "r2", "r3"], "r1", reportStore: reports, snapshotStatus: status);

        var shown = await controller.ReadAppliedSnapshotsAsync(CancellationToken.None);

        shown.Should().ContainSingle().Which.DeclaredSha.Should().Be(ShaY);
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, "The replica does not declare the feature")]
    public async Task A_replica_that_does_not_declare_a_feature_is_an_error_only_while_the_feature_is_managed(bool released, string? expected)
    {
        var reports = new Dictionary<string, ReplicaStatusReport>
        {
            ["r1"] = ReportOf("r1") with { DeclaredSnapshots = [new DeclaredSnapshotStatus("another-feature", ShaX, null, [])] },
        };
        var head = new Reeve.Application.Configuration.Snapshots.AppliedSnapshotFeatureStatus(Feature, null, null, null, null, null, null, null,
            released ? "r1" : null, released ? DateTimeOffset.UtcNow : null);
        var status = Substitute.For<Reeve.Application.Configuration.Snapshots.IAppliedSnapshotStatusReader>();
        status.ReadAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<Reeve.Application.Configuration.Snapshots.AppliedSnapshotFeatureStatus>>([head]));
        var controller = CreateController(BootRows(), ["r1"], "r1", reportStore: reports, snapshotStatus: status);

        var shown = await controller.ReadAppliedSnapshotsAsync(CancellationToken.None);

        shown!.Single(snapshot => snapshot.Feature == Feature).Replicas.Should().ContainSingle().Which.Error.Should().Be(expected);
    }

    private static ISystemClock SystemNow()
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(_ => DateTimeOffset.UtcNow);
        return clock;
    }

    private static ReplicaStatusReport ReportOf(string replicaId, IReadOnlyList<string>? held = null) =>
        new(replicaId, "5.6.0", DateTimeOffset.UtcNow, false, null, true, [], [], true, [], 0, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, held ?? []);

    private static IReadOnlyDictionary<string, ReplicaStatusReport> ReportsFrom(params string[] reporting) =>
        reporting.ToDictionary(id => id, id => ReportOf(id), StringComparer.Ordinal);

    private static IReadOnlyDictionary<string, ReplicaStatusReport> ReportsHolding(Dictionary<string, IReadOnlyList<string>?> held) =>
        held.ToDictionary(pair => pair.Key, pair => ReportOf(pair.Key) with { HeldUnitKinds = pair.Value }, StringComparer.Ordinal);

    private static IReplicaBootStateStore BootRows(params ReplicaBootStateRow[] rows)
    {
        var bootState = Substitute.For<IReplicaBootStateStore>();
        bootState.ReadAllAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<ReplicaBootStateRow>>(rows));
        return bootState;
    }

    private static ReplicaBootStateRow Stopped(string id) => new(id, 0, DateTimeOffset.UtcNow.AddDays(-99), null, null);

    [Fact]
    public async Task Boot_rows_of_replicas_that_left_are_listed_as_history_but_are_not_counted_or_reported_missing()
    {
        var bootState = BootRows(Stopped("old-1"), Stopped("old-2"), Stopped("self"));
        var controller = CreateController(bootState, [LiveMember("self")], "self", reportStore: ReportsFrom("self"));

        var (box, incomplete) = await controller.ReadClusterAsync(new AlertViewer(UserId, new HashSet<string>()), CancellationToken.None);

        incomplete.Should().BeEmpty();
        box.Fact.Should().Be("1 of 1 replica running · 2 stopped");
        var replicas = ((SystemClusterDetail)box.Detail!).Replicas;
        replicas.Select(replica => replica.ReplicaId).Should().BeEquivalentTo("old-1", "old-2", "self");
        replicas.Where(replica => replica.ExpectedToReport).Select(replica => replica.ReplicaId).Should().Equal("self");
    }

    [Fact]
    public async Task A_replica_that_left_ten_minutes_ago_is_still_expected_and_reported_missing_but_one_gone_for_days_is_not()
    {
        var recent = new ReplicaBootStateRow("draining", 0, DateTimeOffset.UtcNow.AddDays(-30), null, null, DateTimeOffset.UtcNow.AddMinutes(-10));
        var bootState = BootRows(Stopped("self"), recent, Stopped("long-gone"));
        var controller = CreateController(bootState, [LiveMember("self")], "self", reportStore: ReportsFrom("self"));

        var (box, incomplete) = await controller.ReadClusterAsync(new AlertViewer(UserId, new HashSet<string>()), CancellationToken.None);

        incomplete.Should().Equal("draining");
        box.Fact.Should().Be("1 of 2 replicas running · 1 stopped");
    }

    private static ReplicaBootStateRow RefusedAt(string id, TimeSpan ago, int failures = 0) => new(id, failures, DateTimeOffset.UtcNow.AddDays(-99),
        DateTimeOffset.UtcNow - ago, BootRefusal.ReasonPrefix + "another build holds a lease", DateTimeOffset.UtcNow - ago);

    [Fact]
    public async Task A_refused_replica_is_listed_with_its_reason_and_puts_the_cluster_box_in_attention()
    {
        var bootState = BootRows(Stopped("self"), RefusedAt("reeve-1", TimeSpan.FromMinutes(2), failures: 2));
        var controller = CreateController(bootState, [LiveMember("self")], "self", reportStore: ReportsFrom("self"));

        var (box, incomplete) = await controller.ReadClusterAsync(new AlertViewer(UserId, new HashSet<string>()), CancellationToken.None);

        var refused = ((SystemClusterDetail)box.Detail!).Replicas.Single(replica => replica.ReplicaId == "reeve-1");
        refused.RefusalReason.Should().Be("another build holds a lease");
        refused.BootState.Should().Be("Refused");
        refused.ExpectedToReport.Should().BeTrue();
        incomplete.Should().Equal("reeve-1");
        box.State.Should().Be("Attention");
        box.Fact.Should().NotContain("failing boots", "a refusal is not a boot failure, whatever streak the row still holds");
    }

    [Fact]
    public async Task A_refusal_older_than_the_recent_bound_is_still_shown_but_no_longer_needs_attention()
    {
        var bootState = BootRows(Stopped("self"), RefusedAt("reeve-1", BootRefusal.RecentFor + TimeSpan.FromMinutes(5)));
        var controller = CreateController(bootState, [LiveMember("self")], "self", reportStore: ReportsFrom("self"));

        var (box, _) = await controller.ReadClusterAsync(new AlertViewer(UserId, new HashSet<string>()), CancellationToken.None);

        ((SystemClusterDetail)box.Detail!).Replicas.Single(replica => replica.ReplicaId == "reeve-1").RefusalReason.Should().NotBeNull();
        box.State.Should().Be("Ok");
    }

    [Fact]
    public async Task A_replica_that_started_after_its_refusal_shows_no_refusal()
    {
        var refused = RefusedAt("reeve-1", TimeSpan.FromMinutes(2)) with { LastSuccessfulBootUtc = DateTimeOffset.UtcNow.AddMinutes(-1) };
        var controller = CreateController(BootRows(Stopped("self"), refused), [LiveMember("self"), LiveMember("reeve-1")], "self", reportStore: ReportsFrom("self", "reeve-1"));

        var (box, _) = await controller.ReadClusterAsync(new AlertViewer(UserId, new HashSet<string>()), CancellationToken.None);

        var replica = ((SystemClusterDetail)box.Detail!).Replicas.Single(item => item.ReplicaId == "reeve-1");
        replica.RefusalReason.Should().BeNull();
        replica.BootState.Should().Be("Running");
    }

    [Fact]
    public async Task A_live_replica_without_a_report_is_still_reported_missing_and_counted()
    {
        var bootState = BootRows(Stopped("old-1"), Stopped("self"), Stopped("peer"));
        var controller = CreateController(bootState, [LiveMember("self"), LiveMember("peer")], "self", reportStore: ReportsFrom("self"));

        var (box, incomplete) = await controller.ReadClusterAsync(new AlertViewer(UserId, new HashSet<string>()), CancellationToken.None);

        incomplete.Should().Equal("peer");
        box.Fact.Should().Be("2 of 2 replicas running · 1 stopped");
        ((SystemClusterDetail)box.Detail!).Replicas.Single(replica => replica.ReplicaId == "peer").ExpectedToReport.Should().BeTrue();
    }

    [Fact]
    public async Task The_plugins_and_secrets_boxes_name_a_running_replica_without_a_fresh_report_as_incomplete()
    {
        var bootState = BootRows(Stopped("self"), Stopped("peer"));
        var controller = CreateController(bootState, [LiveMember("self"), LiveMember("peer")], "self", reportStore: ReportsFrom("self"));
        var incomplete = new List<string>();

        var plugins = await controller.ReadPluginStatusAsync(incomplete, CancellationToken.None);
        var secrets = await controller.ReadSecretProvidersAsync(incomplete, CancellationToken.None);

        incomplete.Should().Equal("peer", "peer");
        plugins.Fact.Should().StartWith("Status reports missing from");
        secrets.Fact.Should().StartWith("Status reports missing from");
    }

    [Theory]
    [InlineData(true, "No external secret provider")]
    [InlineData(false, "Secret provider health not checked yet")]
    public async Task The_secrets_box_says_none_are_configured_only_when_every_replica_reports_it_checked_all_its_providers(
        bool providersKnown, string fact)
    {
        var reports = new Dictionary<string, ReplicaStatusReport>
        {
            ["self"] = ReportOf("self"),
            ["peer"] = ReportOf("peer") with { SecretProvidersKnown = providersKnown },
        };
        var controller = CreateController(BootRows(Stopped("self"), Stopped("peer")), [LiveMember("self"), LiveMember("peer")], "self", reportStore: reports);
        var incomplete = new List<string>();

        var secrets = await controller.ReadSecretProvidersAsync(incomplete, CancellationToken.None);

        incomplete.Should().BeEmpty();
        secrets.Fact.Should().Be(fact);
    }

    [Fact]
    public async Task Each_replica_lists_the_unit_kinds_its_report_says_it_holds_and_a_kind_may_show_on_two_replicas()
    {
        var bootState = BootRows(Stopped("self"), Stopped("peer"), Stopped("old"));
        var held = new Dictionary<string, IReadOnlyList<string>?>
        {
            ["self"] = ["trigger-host", "oauth-token-refresh"],
            ["peer"] = ["trigger-host"],
            ["old"] = [],
        };
        var controller = CreateController(bootState, [LiveMember("self"), LiveMember("peer"), LiveMember("old")], "self", reportStore: ReportsHolding(held));

        var (box, _) = await controller.ReadClusterAsync(new AlertViewer(UserId, new HashSet<string>()), CancellationToken.None);

        var replicas = ((SystemClusterDetail)box.Detail!).Replicas.ToDictionary(replica => replica.ReplicaId);
        replicas["self"].HeldUnitKinds.Should().Equal("trigger-host", "oauth-token-refresh");
        replicas["peer"].HeldUnitKinds.Should().Equal("trigger-host");
        replicas["old"].HeldUnitKinds.Should().BeEmpty();
    }

    [Fact]
    public async Task Open_cluster_replica_id_conflict_alert_sets_box_to_attention()
    {
        var bootState = Substitute.For<IReplicaBootStateStore>();
        bootState.ReadAllAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<ReplicaBootStateRow>>([]));
        var alerts = Substitute.For<IAlertQuery>();
        var conflictAlert = new AlertPage(
            [ConflictAlertItem()],
            1,
            1,
            0);
        alerts.ListAsync(Arg.Any<AlertViewer>(), Arg.Is<AlertListQuery>(q => q.Kind == "cluster.replica_id_conflict"), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(conflictAlert));
        var controller = CreateController(bootState, [LiveMember("self")], "self", alertsStub: alerts);

        var (box, _) = await controller.ReadClusterAsync(new AlertViewer(UserId, new HashSet<string>()), CancellationToken.None);

        box.State.Should().Be("Attention");
        box.Fact.Should().Be("Replica ID conflict");
    }

    [Fact]
    public async Task Failing_boots_fact_names_the_problem_and_a_conflict_alert_is_appended()
    {
        var failing = new ReplicaBootStateRow("self", 3, null, DateTimeOffset.UtcNow.AddSeconds(-30), "boom");
        var bootState = Substitute.For<IReplicaBootStateStore>();
        bootState.ReadAllAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<ReplicaBootStateRow>>([failing]));
        var viewer = new AlertViewer(UserId, new HashSet<string>());

        var (failingOnly, _) = await CreateController(bootState, [LiveMember("self")], "self").ReadClusterAsync(viewer, CancellationToken.None);

        var alerts = Substitute.For<IAlertQuery>();
        alerts.ListAsync(Arg.Any<AlertViewer>(), Arg.Is<AlertListQuery>(q => q.Kind == "cluster.replica_id_conflict"), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new AlertPage([ConflictAlertItem()], 1, 1, 0)));
        var (combined, _) = await CreateController(bootState, [LiveMember("self")], "self", alertsStub: alerts)
            .ReadClusterAsync(viewer, CancellationToken.None);

        failingOnly.State.Should().Be("Attention");
        failingOnly.Fact.Should().Be("Replicas in safe mode or failing boots");
        combined.State.Should().Be("Attention");
        combined.Fact.Should().Be("Replicas in safe mode or failing boots, with a replica ID conflict");
    }

    private static AlertListItem ConflictAlertItem()
    {
        var now = DateTimeOffset.UtcNow;
        var alert = new AlertRecord(Guid.NewGuid(), "cluster-conflict", "cluster.replica_id_conflict",
            new Dictionary<string, string>(), null, IssueSeverity.Error, AlertLifecycle.Condition,
            new AlertPayload("Replica ID conflict", null, null, null, null), true, AlertState.Open,
            1, 1, now, now, null, 1, now, null, null, null, null);
        return new AlertListItem(alert, true, false, []);
    }

    [Fact]
    public async Task The_counts_of_the_status_read_decide_the_conflict_without_a_second_alert_query()
    {
        var bootState = Substitute.For<IReplicaBootStateStore>();
        bootState.ReadAllAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<ReplicaBootStateRow>>([]));
        var alerts = Substitute.For<IAlertQuery>();
        var controller = CreateController(bootState, [LiveMember("self")], "self", alertsStub: alerts);
        var viewer = new AlertViewer(UserId, new HashSet<string>());

        var (conflict, _) = await controller.ReadClusterAsync(viewer, CancellationToken.None, new Dictionary<string, int> { ["cluster.replica_id_conflict"] = 1 });
        var (other, _) = await controller.ReadClusterAsync(viewer, CancellationToken.None, new Dictionary<string, int> { ["cluster.safe_mode"] = 2 });

        (conflict.State, conflict.Fact).Should().Be(("Attention", "Replica ID conflict"));
        other.State.Should().Be("Ok");
        await alerts.DidNotReceiveWithAnyArgs().ListAsync(default!, default!, default);
    }

    [Fact]
    public async Task Different_kind_cluster_alert_does_not_affect_cluster_box()
    {
        var bootState = Substitute.For<IReplicaBootStateStore>();
        bootState.ReadAllAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<ReplicaBootStateRow>>([]));
        var alerts = Substitute.For<IAlertQuery>();
        var noConflictAlerts = new AlertPage([], 0, 0, 0);
        alerts.ListAsync(Arg.Any<AlertViewer>(), Arg.Is<AlertListQuery>(q => q.Kind == "cluster.replica_id_conflict"), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(noConflictAlerts));
        var controller = CreateController(bootState, [LiveMember("self")], "self", alertsStub: alerts);

        var (box, _) = await controller.ReadClusterAsync(new AlertViewer(UserId, new HashSet<string>()), CancellationToken.None);

        box.State.Should().Be("Ok");
        box.Fact.Should().NotContain("replica ID conflict");
    }

    [Fact]
    public async Task Failing_alerts_query_makes_cluster_box_unavailable_while_rest_intact()
    {
        var bootState = Substitute.For<IReplicaBootStateStore>();
        bootState.ReadAllAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<ReplicaBootStateRow>>([]));
        var alerts = Substitute.For<IAlertQuery>();
        alerts.ListAsync(Arg.Any<AlertViewer>(), Arg.Is<AlertListQuery>(q => q.Kind == "cluster.replica_id_conflict"), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<AlertPage>(new InvalidOperationException("database unavailable")));
        var controller = CreateController(bootState, [LiveMember("self")], "self", alertsStub: alerts);

        var (box, _) = await controller.ReadClusterAsync(new AlertViewer(UserId, new HashSet<string>()), CancellationToken.None);

        box.State.Should().Be("Unavailable");
        box.Fact.Should().Contain("unavailable");
    }

    private static IRunningReplicas RunningSet(params string[] ids)
    {
        var running = Substitute.For<IRunningReplicas>();
        running.ReadAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlySet<string>>(ids.ToHashSet()));
        return running;
    }

    private static IRunningReplicas UnreadableRunning()
    {
        var running = Substitute.For<IRunningReplicas>();
        running.ReadAsync(Arg.Any<CancellationToken>()).Returns<IReadOnlySet<string>>(_ => throw new TimeoutException("slow"));
        return running;
    }

    [Fact]
    public async Task Removal_refuses_a_fenced_replica_the_roster_reads_as_running()
    {
        var bootState = Substitute.For<IReplicaBootStateStore>();
        var controller = CreateController(bootState, [LiveMember("self")], recoveryId: "self", running: RunningSet("self", "fenced-peer"));

        var result = await controller.RemoveReplica("fenced-peer", CancellationToken.None);

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        await bootState.DidNotReceive().RemoveIfUnchangedAsync(Arg.Any<ReplicaBootStateRow>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Removal_allows_a_replica_the_roster_does_not_list_as_running()
    {
        var bootState = Substitute.For<IReplicaBootStateStore>();
        var row = new ReplicaBootStateRow("stopped-node", 0, DateTimeOffset.UtcNow, null, null);
        bootState.ReadAllAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<ReplicaBootStateRow>>([row]));
        bootState.RemoveIfUnchangedAsync(row, Arg.Any<CancellationToken>()).Returns(true);
        var controller = CreateController(bootState, [LiveMember("self")], recoveryId: "self", running: RunningSet("self"));

        var result = await controller.RemoveReplica("stopped-node", CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
    }

    [Fact]
    public async Task Removal_answers_503_and_removes_nothing_when_the_roster_cannot_be_read()
    {
        var bootState = Substitute.For<IReplicaBootStateStore>();
        var controller = CreateController(bootState, [LiveMember("self")], recoveryId: "self", running: UnreadableRunning());

        var result = await controller.RemoveReplica("stopped-node", CancellationToken.None);

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        await bootState.DidNotReceive().RemoveIfUnchangedAsync(Arg.Any<ReplicaBootStateRow>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Logs_of_a_replica_the_roster_does_not_list_as_running_answer_404_without_asking()
    {
        var relay = Substitute.For<IReplicaRequestRelay>();
        var controller = CreateController(Substitute.For<IReplicaBootStateStore>(), [LiveMember("self")], recoveryId: "self",
            running: RunningSet("self"), relay: relay);

        var result = await controller.Logs("stopped-node", 10, CancellationToken.None);

        result.Result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        await relay.DidNotReceiveWithAnyArgs().SendToReplicaAsync(default!, default!, default!, default, default);
    }

    [Theory]
    [InlineData("self")]
    [InlineData("peer")]
    public async Task Logs_of_this_replica_and_of_a_peer_are_refused_while_diagnostic_logs_is_off(string replicaId)
    {
        var relay = Substitute.For<IReplicaRequestRelay>();
        var controller = CreateController(Substitute.For<IReplicaBootStateStore>(), [LiveMember("self")], recoveryId: "self",
            running: RunningSet("self", "peer"), relay: relay,
            capabilities: DeploymentCapabilities.Off(Reeve.Application.Configuration.CapabilitySwitches.DiagnosticLogs));

        var refused = async () => await controller.Logs(replicaId, 10, CancellationToken.None);

        (await refused.Should().ThrowAsync<Reeve.Application.Configuration.CapabilitySwitchedOffException>())
            .Which.Capability.Should().Be(Reeve.Application.Configuration.CapabilitySwitches.DiagnosticLogs.Capability);
        await relay.DidNotReceiveWithAnyArgs().SendToReplicaAsync(default!, default!, default!, default, default);
    }

    [Fact]
    public async Task Logs_of_this_replica_are_served_while_diagnostic_logs_is_on()
    {
        var controller = CreateController(Substitute.For<IReplicaBootStateStore>(), [LiveMember("self")], recoveryId: "self",
            running: RunningSet("self"), capabilities: DeploymentCapabilities.All);

        var result = await controller.Logs("self", 10, CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task Logs_answer_503_when_the_roster_cannot_be_read_not_404()
    {
        var relay = Substitute.For<IReplicaRequestRelay>();
        var controller = CreateController(Substitute.For<IReplicaBootStateStore>(), [LiveMember("self")], recoveryId: "self",
            running: UnreadableRunning(), relay: relay);

        var result = await controller.Logs("peer", 10, CancellationToken.None);

        result.Result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        await relay.DidNotReceiveWithAnyArgs().SendToReplicaAsync(default!, default!, default!, default, default);
    }

    [Fact]
    public async Task Logs_of_a_running_peer_are_asked_by_replica_id_and_returned()
    {
        var relay = Substitute.For<IReplicaRequestRelay>();
        var body = System.Text.Json.JsonSerializer.Serialize(
            new SystemReplicaLogsResponse("peer", [], false), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        relay.SendToReplicaAsync("peer", Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(new ReplicaRelayOutcome.Answered(body));
        var controller = CreateController(Substitute.For<IReplicaBootStateStore>(), [LiveMember("self")], recoveryId: "self",
            running: RunningSet("self", "peer"), relay: relay);

        var result = await controller.Logs("peer", 10, CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<SystemReplicaLogsResponse>().Which.ReplicaId.Should().Be("peer");
    }

    [Theory]
    [MemberData(nameof(UnansweredOutcomes))]
    public async Task Logs_a_peer_did_not_return_answer_503(ReplicaRelayOutcome outcome)
    {
        var relay = Substitute.For<IReplicaRequestRelay>();
        relay.SendToReplicaAsync("peer", Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(outcome);
        var controller = CreateController(Substitute.For<IReplicaBootStateStore>(), [LiveMember("self")], recoveryId: "self",
            running: RunningSet("self", "peer"), relay: relay);

        var result = await controller.Logs("peer", 10, CancellationToken.None);

        result.Result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
    }

    public static TheoryData<ReplicaRelayOutcome> UnansweredOutcomes => new()
    {
        new ReplicaRelayOutcome.NotTaken(),
        new ReplicaRelayOutcome.NoAnswer(),
        new ReplicaRelayOutcome.Failed(),
        new ReplicaRelayOutcome.TargetGone(),
    };

    private static SystemStatusController CreateController(
        IReplicaBootStateStore bootState,
        IReadOnlyList<string> liveMembers,
        string recoveryId,
        IReplicaRosterReader? roster = null,
        IAlertQuery? alertsStub = null,
        IReadOnlyDictionary<string, ReplicaStatusReport>? reportStore = null,
        IRunningReplicas? running = null,
        IReplicaRequestRelay? relay = null,
        Reeve.Application.Configuration.Snapshots.IAppliedSnapshotStatusReader? snapshotStatus = null,
        Reeve.Application.Configuration.IDeploymentCapabilities? capabilities = null)
    {
        var alerts = alertsStub ?? Substitute.For<IAlertQuery>();
        if (alertsStub == null)
            alerts.ListAsync(Arg.Any<AlertViewer>(), Arg.Any<AlertListQuery>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new AlertPage([], 0, 0, 0)));
        if (running is null)
        {
            running = Substitute.For<IRunningReplicas>();
            running.ReadAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlySet<string>>(liveMembers.ToHashSet(StringComparer.Ordinal)));
        }
        var mode = Substitute.For<IOwnershipCoordinationMode>();
        mode.IsClustered.Returns(true);
        var identity = new RecoveryReplicaIdentity(recoveryId);
        var options = Options.Create(new CoordinationOptions());
        var controller = new SystemStatusController(
            bootState, roster ?? new ReplicaRosterReader(bootState, ClusterStatusOf(liveMembers, running, reportStore), TimeProvider.System, identity, mode, options,
                SystemNow(), NullLogger<ReplicaRosterReader>.Instance), running, identity, relay!,
            null!, Substitute.For<IAuditWriter>(), alerts, null!, null!, null!, null!, null!, null!, null!, null!,
            null!, null!, new StartupLogBuffer(), Substitute.For<Reeve.Infrastructure.Plugins.IPluginHealthView>(), null!,
            Reeve.Infrastructure.Configuration.Managed.ManagedFeatureSet.None, Substitute.For<Reeve.Application.Configuration.IManagedConfigurationErrors>(),
            NullLogger<SystemStatusController>.Instance, capabilities ?? DeploymentCapabilities.All,
            Substitute.For<Reeve.Application.Configuration.IDeclaredCapabilities>(), new Reeve.Application.Versioning.HostRuntimeVersion(10), Substitute.For<Reeve.Infrastructure.Plugins.IPluginInstanceManager>(), snapshotStatus);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, UserId.ToString())], "test")),
            },
        };
        return controller;
    }

    private static IClusterStatus ClusterStatusOf(
        IReadOnlyList<string> liveMembers, IRunningReplicas running, IReadOnlyDictionary<string, ReplicaStatusReport>? reports)
    {
        var runningIds = liveMembers.ToHashSet(StringComparer.Ordinal);
        try { runningIds.UnionWith(running.ReadAsync(CancellationToken.None).GetAwaiter().GetResult()); }
        catch (Exception) { }
        var ids = runningIds.Concat((reports ?? new Dictionary<string, ReplicaStatusReport>()).Keys).Distinct(StringComparer.Ordinal).ToArray();
        var members = ids.Select(id => new Reeve.Cluster.ClusterMemberStatus
        {
            ReplicaId = id,
            Epoch = 1,
            State = runningIds.Contains(id) ? "active" : "draining",
            LeaseExpiresAt = DateTimeOffset.UtcNow.AddSeconds(runningIds.Contains(id) ? 20 : -5),
            LeaseValid = runningIds.Contains(id),
            AppliedSeq = 0,
            ServingSince = null,
            Version = "5.6.0",
            Protocol = 1,
            Sections = reports is not null && reports.TryGetValue(id, out var report) ? [Section(report)] : [],
            Fences = [],
        }).ToArray();
        var status = Substitute.For<IClusterStatus>();
        status.ReadAsync(Arg.Any<CancellationToken>()).Returns(_ =>
            Task.FromResult(new ClusterStatusRead { ReadAt = DateTimeOffset.UtcNow, Members = members }));
        return status;
    }

    private static ClusterStatusSection Section(ReplicaStatusReport report) => new()
    {
        Name = ReeveStatusSection.SectionName,
        Age = TimeSpan.Zero,
        Values = System.Text.Json.JsonSerializer.SerializeToElement(new ReeveStatusValues
        {
            ProcessId = Guid.NewGuid(),
            ProcessStartedAtUtc = report.ProcessStartedAtUtc,
            SafeMode = report.SafeMode,
            SafeModeReason = report.SafeModeReason,
            PluginFaultsKnown = report.PluginFaultsKnown,
            FaultedPlugins = report.FaultedPlugins,
            PluginsWaitingForSecret = report.PluginsWaitingForSecret,
            SecretProvidersKnown = report.SecretProvidersKnown,
            SecretProviders = report.SecretProviders,
            UnresolvedSecretReferences = report.UnresolvedSecretReferences,
            UnresolvedSecretReferencesScannedAtUtc = report.UnresolvedSecretReferencesScannedAtUtc,
            HeldUnitKinds = report.HeldUnitKinds ?? [],
            DeclaredSnapshots = report.DeclaredSnapshots,
        }.ToSectionValues()),
    };

    [Fact]
    public async Task An_alert_box_serialises_its_alerts_as_alert_contracts_and_leaves_its_detail_empty()
    {
        var at = new DateTimeOffset(2026, 10, 9, 10, 0, 0, TimeSpan.Zero);
        var alertId = Guid.Parse("11111111-1111-4111-8111-111111111111");
        var record = new AlertRecord(alertId, "automation.references_missing:a", "automation.references_missing",
            new Dictionary<string, string> { ["automationId"] = "22222222-2222-4222-8222-222222222222" }, null, IssueSeverity.Warning,
            AlertLifecycle.Condition, new AlertPayload("Automation 'Hall': places naming removed devices or helpers: 1.", null, null, null, null),
            true, AlertState.Open, 1, 1, at, at, null, 1, at, null, null, null, null);
        var suppression = new AlertSuppression(record.Fingerprint, AlertSuppressionMode.Snoozed, IssueSeverity.Warning, at.AddHours(1), UserId, at, null, null);
        var alerts = Substitute.For<IAlertQuery>();
        alerts.ListAsync(Arg.Any<AlertViewer>(), Arg.Any<AlertListQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new AlertPage([new AlertListItem(record, true, false, [suppression])], 1, 1, 0)));
        var controller = CreateController(Substitute.For<IReplicaBootStateStore>(), [LiveMember("self")], recoveryId: "self", alertsStub: alerts);
        var viewer = new AlertViewer(UserId, new HashSet<string>(StringComparer.Ordinal) { PermissionCodes.AutomationsManage });

        var box = await controller.ReadAlertBoxAsync("automations", viewer,
            new Dictionary<string, int>(StringComparer.Ordinal) { ["automation.references_missing"] = 1 }, CancellationToken.None);

        var json = JsonSerializer.SerializeToElement(box, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        json.GetProperty("detail").ValueKind.Should().Be(JsonValueKind.Null);
        var alert = json.GetProperty("alerts").EnumerateArray().Should().ContainSingle().Subject;
        alert.GetProperty("id").GetGuid().Should().Be(alertId);
        alert.GetProperty("box").GetString().Should().Be("AutomationsAndDevices");
        alert.GetProperty("severity").GetString().Should().Be("Warning");
        alert.GetProperty("lifecycle").GetString().Should().Be("Condition");
        alert.GetProperty("state").GetString().Should().Be("Open");
        alert.GetProperty("needsAttention").GetBoolean().Should().BeTrue();
        alert.GetProperty("canAct").GetBoolean().Should().BeTrue();
        alert.TryGetProperty("fingerprint", out _).Should().BeFalse();
        alert.TryGetProperty("payload", out _).Should().BeFalse();
        var snooze = alert.GetProperty("suppressions").EnumerateArray().Should().ContainSingle().Subject;
        snooze.GetProperty("mode").GetString().Should().Be("Snoozed");
        snooze.GetProperty("severity").GetString().Should().Be("Warning");
    }

    [Fact]
    public async Task A_quiet_alert_box_writes_an_empty_alert_list()
    {
        var controller = CreateController(Substitute.For<IReplicaBootStateStore>(), [LiveMember("self")], recoveryId: "self");

        var box = await controller.ReadAlertBoxAsync("automations", new AlertViewer(UserId, new HashSet<string>()),
            new Dictionary<string, int>(StringComparer.Ordinal), CancellationToken.None);

        box.State.Should().Be("Ok");
        box.Detail.Should().BeNull();
        box.Alerts.Should().BeEmpty();
    }

    private static string LiveMember(string id) => id;
}
