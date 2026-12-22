using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Api.Controllers;
using Reeve.Application.Alerts;
using Reeve.Application.Configuration;
using Reeve.Application.Configuration.Snapshots;
using Reeve.Application.ReplicaStatus;
using Reeve.Application.Versioning;
using Reeve.Contracts;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Secrets;

namespace Reeve.Api.Tests.Controllers;

public sealed class SystemStatusControllerTests
{
    private const string Feature = "snapshot-test";

    private static readonly Guid UserId = Guid.Parse("5fc2b5cf-cbda-44ae-8b7d-e23b57b169c0");

    private static readonly DateTimeOffset StartedAt = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private static readonly string ShaX = new('a', 64);

    private static readonly string ShaY = new('b', 64);

    [Fact]
    public async Task The_cluster_box_lists_every_replica_and_a_silent_one_makes_it_need_attention()
    {
        var controller = Controller(FleetOf(Answering("self", isCurrent: true), Silent("peer")));
        var incomplete = new List<string>();

        var box = await controller.ReadClusterAsync(incomplete, CancellationToken.None);

        box.State.Should().Be("Attention");
        box.Fact.Should().Be("1 of 2 replicas answer");
        box.Detail.Should().BeOfType<SystemReplicasDetail>().Which.Replicas.Should().Equal(
            new SystemReplica("peer", "1.6.0", "10.0.0.7", StartedAt, IsCurrent: false, Answered: false),
            new SystemReplica("self", "1.6.0", "10.0.0.7", StartedAt, IsCurrent: true, Answered: true));
        incomplete.Should().Equal("peer");
    }

    [Fact]
    public async Task Replicas_that_all_answer_leave_the_status_complete()
    {
        var controller = Controller(FleetOf(Answering("self"), Answering("peer")));
        var incomplete = new List<string>();

        var box = await controller.ReadClusterAsync(incomplete, CancellationToken.None);

        (box.State, box.Fact).Should().Be(("Ok", "2 of 2 replicas answer"));
        incomplete.Should().BeEmpty();
    }

    [Fact]
    public async Task The_cluster_box_is_unavailable_when_the_replicas_cannot_be_read()
    {
        var reports = Substitute.For<IFleetReports>();
        reports.ReadAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("unreadable"));

        var box = await Controller(reports).ReadClusterAsync([], CancellationToken.None);

        box.State.Should().Be("Unavailable");
    }

    [Fact]
    public async Task One_request_asks_the_replicas_once_whatever_the_number_of_boxes()
    {
        var reports = Reading(FleetOf(Answering("self")));
        var controller = Controller(reports);

        await controller.ReadClusterAsync([], CancellationToken.None);
        await controller.ReadVersionAsync(CancellationToken.None);
        await controller.ReadPluginStatusAsync([], CancellationToken.None);
        await controller.ReadSecretProvidersAsync([], CancellationToken.None);

        await reports.Received(1).ReadAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_version_box_counts_the_builds_of_the_silent_replicas_too()
    {
        var controller = Controller(FleetOf(Answering("a"), Answering("b"), Silent("c") with { Build = "1.7.0" }));

        var box = await controller.ReadVersionAsync(CancellationToken.None);

        (box.State, box.Fact).Should().Be(("Attention", "1.6.0 on 2, 1.7.0 on 1"));
    }

    [Fact]
    public async Task The_plugins_and_secrets_boxes_name_a_silent_replica_as_incomplete()
    {
        var controller = Controller(FleetOf(Answering("self"), Silent("peer")));
        var incomplete = new List<string>();

        var plugins = await controller.ReadPluginStatusAsync(incomplete, CancellationToken.None);
        var secrets = await controller.ReadSecretProvidersAsync(incomplete, CancellationToken.None);

        incomplete.Should().Equal("peer", "peer");
        plugins.Fact.Should().StartWith("Status reports missing from 1 replica");
        secrets.Fact.Should().StartWith("Status reports missing from 1 replica");
    }

    [Theory]
    [InlineData(true, "No external secret provider")]
    [InlineData(false, "Secret provider health not checked yet")]
    public async Task The_secrets_box_says_none_are_configured_only_when_every_replica_reports_it_checked_all_its_providers(
        bool providersKnown, string fact)
    {
        var peer = Answering("peer");
        var controller = Controller(FleetOf(Answering("self"), peer with { Report = peer.Report! with { SecretProvidersKnown = providersKnown } }));
        var incomplete = new List<string>();

        var secrets = await controller.ReadSecretProvidersAsync(incomplete, CancellationToken.None);

        incomplete.Should().BeEmpty();
        secrets.Fact.Should().Be(fact);
    }

    [Fact]
    public async Task The_declaration_shown_for_a_feature_is_the_one_most_replicas_report()
    {
        var controller = Controller(
            FleetOf(Declaring("r1", Feature, ShaX), Declaring("r2", Feature, ShaY), Declaring("r3", Feature, ShaY)), snapshots: SnapshotHeads());

        var shown = await controller.ReadAppliedSnapshotsAsync(CancellationToken.None);

        shown.Should().ContainSingle().Which.DeclaredSha.Should().Be(ShaY);
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, "The replica does not declare the feature")]
    public async Task A_replica_that_does_not_declare_a_feature_is_an_error_only_while_the_feature_is_managed(bool released, string? expected)
    {
        var head = new AppliedSnapshotFeatureStatus(Feature, null, null, null, null, null, null, null,
            released ? "r1" : null, released ? StartedAt : null);
        var controller = Controller(FleetOf(Declaring("r1", "another-feature", ShaX)), snapshots: SnapshotHeads(head));

        var shown = await controller.ReadAppliedSnapshotsAsync(CancellationToken.None);

        shown!.Single(snapshot => snapshot.Feature == Feature).Replicas.Should().ContainSingle().Which.Error.Should().Be(expected);
    }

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
        var controller = Controller(FleetOf(Answering("self")), alerts: alerts);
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
        var controller = Controller(FleetOf(Answering("self")));

        var box = await controller.ReadAlertBoxAsync("automations", new AlertViewer(UserId, new HashSet<string>()),
            new Dictionary<string, int>(StringComparer.Ordinal), CancellationToken.None);

        box.State.Should().Be("Ok");
        box.Detail.Should().BeNull();
        box.Alerts.Should().BeEmpty();
    }

    private static Fleet FleetOf(params FleetReplica[] replicas) => new(replicas);

    private static FleetReplica Silent(string id) => new(id, "1.6.0", "10.0.0.7", StartedAt, IsCurrent: false, Report: null);

    private static FleetReplica Answering(string id, bool isCurrent = false) => Silent(id) with
    {
        IsCurrent = isCurrent,
        Report = new ReplicaStatusReport(id, "1.6.0", StartedAt, false, null, true, [], [], true, [], 0, StartedAt, StartedAt, []),
    };

    private static FleetReplica Declaring(string id, string feature, string sha)
    {
        var replica = Answering(id);
        return replica with { Report = replica.Report! with { DeclaredSnapshots = [new DeclaredSnapshotStatus(feature, sha, null, [])] } };
    }

    private static IFleetReports Reading(Fleet fleet)
    {
        var reports = Substitute.For<IFleetReports>();
        reports.ReadAsync(Arg.Any<CancellationToken>()).Returns(fleet);
        return reports;
    }

    private static IAppliedSnapshotStatusReader SnapshotHeads(params AppliedSnapshotFeatureStatus[] heads)
    {
        var reader = Substitute.For<IAppliedSnapshotStatusReader>();
        reader.ReadAsync(Arg.Any<CancellationToken>()).Returns(heads);
        return reader;
    }

    private static SystemStatusController Controller(Fleet fleet, IAlertQuery? alerts = null, IAppliedSnapshotStatusReader? snapshots = null) =>
        Controller(Reading(fleet), alerts, snapshots);

    private static SystemStatusController Controller(IFleetReports reports, IAlertQuery? alerts = null, IAppliedSnapshotStatusReader? snapshots = null) =>
        new(reports, alerts ?? Substitute.For<IAlertQuery>(), null!, null!, new SecretDiagnosticsSnapshot(), null!, null!, null!, null!, null!, null!, null!,
            Substitute.For<IPluginHealthView>(), null!, ManagedFeatureSet.None, Substitute.For<IManagedConfigurationErrors>(),
            NullLogger<SystemStatusController>.Instance, DeploymentCapabilities.All, Substitute.For<IDeclaredCapabilities>(),
            new HostRuntimeVersion(10), snapshots);
}
