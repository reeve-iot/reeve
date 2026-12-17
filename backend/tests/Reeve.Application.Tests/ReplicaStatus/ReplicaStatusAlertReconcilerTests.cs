using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Bootstrap;
using Reeve.Application.Configuration;
using Reeve.Application.ReplicaStatus;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Tests.Shared;

namespace Reeve.Application.Tests.ReplicaStatus;

public sealed class ReplicaStatusAlertReconcilerTests
{
    private const string Own = "reeve-0";
    private static readonly DateTimeOffset T0 = new(2026, 10, 9, 8, 0, 0, TimeSpan.Zero);
    private static readonly Guid Matter = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid Esphome = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");

    private readonly FakeReports reports = new();
    private readonly FixedPoolAlertFacts poolFacts = new() { ReaderStartedAtUtc = T0 };
    private readonly FakeAlertStore alerts = new();
    private readonly Dictionary<Guid, string> names = new() { [Matter] = "Matter", [Esphome] = "ESPHome" };
    private readonly ISystemClock clock = Substitute.For<ISystemClock>();
    private readonly ReplicaStatusAlertReconciler reconciler;

    public ReplicaStatusAlertReconcilerTests()
    {
        clock.UtcNow.Returns(_ => alerts.Now);
        var instanceNames = Substitute.For<IPluginInstanceNames>();
        instanceNames.ResolveAsync(default!, default).ReturnsForAnyArgs(call =>
            Task.FromResult<IReadOnlyDictionary<Guid, string>>(call.Arg<IReadOnlyCollection<Guid>>()
                .Where(names.ContainsKey).ToDictionary(id => id, id => names[id])));
        var roster = Substitute.For<IReplicaRosterReader>();
        roster.ReadAsync(default).ReturnsForAnyArgs(_ => Task.FromResult(reports.Roster(alerts.Now)));
        reconciler = new ReplicaStatusAlertReconciler(roster, instanceNames, alerts, alerts, poolFacts,
            clock, NullLogger<ReplicaStatusAlertReconciler>.Instance);
    }

    private static ReplicaStatusReport Report(string replica, bool safeMode = false, string? safeReason = null,
        FaultedPluginStatus[]? faulted = null, SecretWaitStatus[]? waiting = null, SecretProviderStatus[]? providers = null,
        int? unresolved = 0, bool pluginsKnown = true, bool providersKnown = true, DateTimeOffset? scannedAt = null,
        ManagedConfigurationError[]? configuration = null, bool configurationKnown = true,
        ManagedConfigurationError[]? awaitingRestart = null, bool awaitingRestartKnown = true,
        PoolNotConnectedStatus[]? pools = null, bool poolsKnown = true, string[]? hosted = null,
        PoolClientFaultStatus[]? clientFaults = null, bool clientFaultsKnown = true) =>
        new(replica, "1.0.0", T0, safeMode, safeReason, pluginsKnown, faulted ?? [], waiting ?? [], providersKnown, providers ?? [],
            unresolved, scannedAt ?? T0, T0, [], null, null, configurationKnown ? configuration ?? [] : null,
            ManagedConfigurationAwaitingRestart: awaitingRestartKnown ? awaitingRestart ?? [] : null,
            PoolsNotConnected: poolsKnown ? pools ?? [] : null,
            HostedPools: [.. (hosted ?? []).Select(pool => new HostedPoolStatus(pool, Guid.NewGuid(), T0, "1.0.0", []))],
            PoolClientFaults: clientFaultsKnown ? clientFaults ?? [] : null);

    private static FaultedPluginStatus Fault(Guid id, string message = "boom") => new(id, "matter", message);

    private Task<ReplicaStatusReconcileResult> Pass() => reconciler.ReconcileAsync(CancellationToken.None);

    private async Task PassFor(TimeSpan span)
    {
        for (var elapsed = TimeSpan.Zero; elapsed < span; elapsed += TimeSpan.FromSeconds(30))
        {
            alerts.Now += TimeSpan.FromSeconds(30);
            await Pass();
        }
    }

    private AlertRecord? Alert(string kind, params (string Name, string Value)[] parameters)
    {
        var definition = AlertKindCatalog.All[kind];
        var fingerprint = AlertFingerprint.Create(definition, parameters.ToDictionary(p => p.Name, p => (string?)p.Value));
        return alerts.Find(fingerprint.Hash);
    }

    private AlertRecord? LoadFault(Guid instance) => Alert("plugin.load_fault", ("pluginInstanceId", instance.ToString("D")));

    private AlertRecord? ConfigurationAlert(string feature, string replica) =>
        Alert("configuration.invalid", ("feature", feature), ("replica", replica));

    private static ManagedConfigurationError Refused(string feature, string reason) => new(feature, reason, T0);

    [Fact]
    public async Task A_managed_configuration_a_replica_refused_raises_an_alert_naming_the_feature_replica_and_reason()
    {
        reports.Set(Report(Own, configuration: [Refused("egress", "Entries:1:Kind must be Host")]));

        await Pass();

        var alert = ConfigurationAlert("egress", Own)!;
        alert.State.Should().Be(AlertState.Open);
        alert.Payload.Message.Should().Contain("'egress'").And.Contain(Own).And.Contain("Entries:1:Kind must be Host");
    }

    [Fact]
    public async Task A_refused_section_says_the_last_valid_configuration_stays_in_force_and_a_held_back_rule_does_not()
    {
        reports.Set(Report(Own, configuration: [Refused("egress", "bad"), Refused(ManagedConfigurationError.OidcLocalLoginRule, "DisableLocalLogin is not applied")]));

        await Pass();

        ConfigurationAlert("egress", Own)!.Payload.Message.Should().Contain("last valid configuration stays in force");
        ConfigurationAlert(ManagedConfigurationError.OidcLocalLoginRule, Own)!.Payload.Message.Should().NotContain("last valid");
    }

    [Fact]
    public async Task A_managed_configuration_alert_resolves_when_the_replica_no_longer_reports_the_refusal()
    {
        reports.Set(Report(Own, configuration: [Refused("egress", "bad")]));
        await Pass();

        reports.Set(Report(Own));
        await Pass();

        ConfigurationAlert("egress", Own)!.State.Should().Be(AlertState.Resolved);
    }

    [Fact]
    public async Task A_managed_configuration_alert_of_a_replica_that_left_the_fleet_resolves()
    {
        reports.Set(Report(Own));
        reports.Set(Report("reeve-1", configuration: [Refused("egress", "bad")]));
        await Pass();
        ConfigurationAlert("egress", "reeve-1")!.State.Should().Be(AlertState.Open);

        reports.Leave("reeve-1");
        alerts.Now += TimeSpan.FromHours(25);
        await Pass();

        ConfigurationAlert("egress", "reeve-1")!.State.Should().Be(AlertState.Resolved);
    }

    [Fact]
    public async Task A_managed_configuration_alert_stays_open_while_a_replica_does_not_report_managed_errors_at_all()
    {
        reports.Set(Report(Own, configuration: [Refused("egress", "bad")]));
        await Pass();

        reports.Set(Report(Own, configurationKnown: false));
        await Pass();

        ConfigurationAlert("egress", Own)!.State.Should().Be(AlertState.Open);
    }

    private AlertRecord? AwaitingRestartAlert(string feature, string replica) =>
        Alert("configuration.pending", ("feature", feature), ("replica", replica));

    private static ManagedConfigurationError Waiting(string feature) =>
        new(feature, "Managed:Capabilities changed after the start; it applies at the next restart", T0);

    [Fact]
    public async Task A_declaration_waiting_for_a_restart_raises_a_pending_alert_on_every_replica_that_reports_it()
    {
        reports.Set(Report(Own, awaitingRestart: [Waiting("capabilities")]));
        reports.Set(Report("reeve-1", awaitingRestart: [Waiting("capabilities")]));

        await Pass();

        foreach (var replica in new[] { Own, "reeve-1" })
        {
            var alert = AwaitingRestartAlert("capabilities", replica)!;
            alert.State.Should().Be(AlertState.Open);
            alert.Severity.Should().Be(IssueSeverity.Warning);
            alert.Payload.Message.Should().Contain("'capabilities'").And.Contain(replica).And.Contain("restart");
            AlertRules.NeedsAttention(alert, [], alerts.Now).Should().BeTrue();
        }
    }

    [Fact]
    public async Task A_pending_alert_resolves_once_the_restarted_replica_no_longer_reports_the_wait()
    {
        reports.Set(Report(Own, awaitingRestart: [Waiting("capabilities")]));
        await Pass();

        reports.Set(Report(Own));
        await Pass();

        AwaitingRestartAlert("capabilities", Own)!.State.Should().Be(AlertState.Resolved);
    }

    [Fact]
    public async Task A_pending_alert_stays_open_while_a_replica_does_not_report_restart_waits_at_all()
    {
        reports.Set(Report(Own, awaitingRestart: [Waiting("capabilities")]));
        await Pass();

        reports.Set(Report(Own, awaitingRestartKnown: false));
        await Pass();

        AwaitingRestartAlert("capabilities", Own)!.State.Should().Be(AlertState.Open);
    }

    [Fact]
    public async Task A_pending_alert_of_an_applied_snapshot_is_left_to_its_own_owner()
    {
        alerts.SeedOpen("configuration.pending", new Dictionary<string, string> { ["feature"] = "workload-providers" });
        reports.Set(Report(Own));

        await Pass();

        alerts.OpenCount("configuration.pending").Should().Be(1);
    }

    [Fact]
    public async Task A_plugin_faulted_on_a_replica_raises_one_alert_naming_the_instance_replica_and_reason()
    {
        reports.Set(Report(Own, faulted: [Fault(Matter, "no module")]));

        await Pass();

        var alert = LoadFault(Matter)!;
        alert.State.Should().Be(AlertState.Open);
        alert.Severity.Should().Be(IssueSeverity.Error);
        alert.Payload.Message.Should().Be("'Matter' failed to start on reeve-0: no module.");
        alerts.OpenCount("plugin.load_fault").Should().Be(1);
    }

    private AlertRecord? PoolAlert(string poolId) => Alert("plugin.pool_not_connected", ("poolId", poolId));

    [Fact]
    public async Task A_pool_that_is_not_available_raises_one_alert_naming_the_pool_the_replica_the_time_and_the_waiting_instances()
    {
        reports.Set(Report(Own, pools: [new PoolNotConnectedStatus("garage", T0.AddMinutes(-5), 3)]));
        reports.Set(Report("reeve-1", pools: [new PoolNotConnectedStatus("attic", null, 1)]));

        await Pass();

        var garage = PoolAlert("garage")!;
        garage.State.Should().Be(AlertState.Open);
        garage.Severity.Should().Be(IssueSeverity.Error);
        garage.Payload.Message.Should().Be("The pool 'garage' is not available on reeve-0: it was last available until 2026-10-09 07:55:00Z. Plugin instances waiting for it: 3.");
        garage.Payload.MetadataJson.Should().Be("""{"replicas":["reeve-0"],"poolId":"garage"}""");
        PoolAlert("attic")!.Payload.Message.Should().Be("The pool 'attic' is not available on reeve-1: it has not been available since the backend started. Plugin instances waiting for it: 1.");
        alerts.OpenCount("plugin.pool_not_connected").Should().Be(2);
    }

    private static ConnectingPoolFact ConnectingPool(string id, int required = 1, int waiting = 0, DateTimeOffset? created = null) =>
        new(id, created, required, waiting);

    private async Task PassAfterTheFirstDialWindow()
    {
        alerts.Now = T0 + FixedPoolAlertFacts.FirstDialWindow + TimeSpan.FromSeconds(1);
        await Pass();
    }

    [Fact]
    public async Task A_pool_that_connects_and_that_no_replica_hosts_raises_one_alert_naming_any_replica()
    {
        poolFacts.Pools.Add(ConnectingPool("garage", waiting: 3));
        reports.Set(Report(Own));
        reports.Set(Report("reeve-1"));

        await PassAfterTheFirstDialWindow();

        var garage = PoolAlert("garage")!;
        garage.State.Should().Be(AlertState.Open);
        garage.Severity.Should().Be(IssueSeverity.Error);
        garage.Payload.Message.Should().Be("The pool 'garage' is not available on any replica: no replica hosts it now. Plugin instances waiting for it: 3.");
        garage.Payload.MetadataJson.Should().Be("""{"replicas":[],"poolId":"garage","lostEverywhere":true}""");
        alerts.OpenCount("plugin.pool_not_connected").Should().Be(1);
    }

    [Fact]
    public async Task The_cluster_alert_is_raised_whether_or_not_an_instance_waits()
    {
        poolFacts.Pools.Add(ConnectingPool("garage", waiting: 0));
        reports.Set(Report(Own));

        await PassAfterTheFirstDialWindow();

        PoolAlert("garage")!.Payload.Message.Should().EndWith("Plugin instances waiting for it: 0.");
    }

    [Fact]
    public async Task A_pool_that_requires_no_process_raises_no_alert()
    {
        poolFacts.Pools.Add(ConnectingPool("garage", required: 0, waiting: 2));
        reports.Set(Report(Own));

        await PassAfterTheFirstDialWindow();

        PoolAlert("garage").Should().BeNull();
    }

    [Fact]
    public async Task A_pool_within_the_first_dial_window_raises_no_alert()
    {
        poolFacts.Pools.Add(ConnectingPool("garage"));
        reports.Set(Report(Own));

        alerts.Now = T0 + FixedPoolAlertFacts.FirstDialWindow - TimeSpan.FromSeconds(1);
        await Pass();

        PoolAlert("garage").Should().BeNull();
    }

    [Fact]
    public async Task A_pool_the_reading_replica_hosts_raises_no_alert()
    {
        poolFacts.Pools.Add(ConnectingPool("garage"));
        poolFacts.HostedHere.Add("garage");
        reports.Set(Report(Own));

        await PassAfterTheFirstDialWindow();

        PoolAlert("garage").Should().BeNull();
    }

    [Fact]
    public async Task The_cluster_alert_clears_at_the_first_pass_whose_counted_report_lists_the_pool()
    {
        poolFacts.Pools.Add(ConnectingPool("garage"));
        reports.Set(Report(Own));
        reports.Set(Report("reeve-1"));
        await PassAfterTheFirstDialWindow();
        PoolAlert("garage")!.State.Should().Be(AlertState.Open);

        reports.Set(Report("reeve-1", hosted: ["garage"]));
        reports.Counted.Add("reeve-1");
        await Pass();

        PoolAlert("garage")!.State.Should().Be(AlertState.Resolved);
    }

    [Fact]
    public async Task A_report_of_a_replica_that_is_not_counted_does_not_clear_the_cluster_alert()
    {
        poolFacts.Pools.Add(ConnectingPool("garage"));
        reports.Set(Report(Own));
        reports.Set(Report("reeve-1", hosted: ["garage"]));

        await PassAfterTheFirstDialWindow();

        PoolAlert("garage")!.State.Should().Be(AlertState.Open);
    }

    [Fact]
    public async Task A_replicas_own_not_connected_entry_for_a_pool_that_connects_raises_nothing_on_a_cluster()
    {
        poolFacts.Pools.Add(ConnectingPool("garage"));
        poolFacts.HostedHere.Add("garage");
        reports.Set(Report(Own, pools: [new PoolNotConnectedStatus("garage", T0, 2)]));

        await PassAfterTheFirstDialWindow();

        PoolAlert("garage").Should().BeNull();
    }

    [Fact]
    public async Task A_replicas_not_connected_entry_for_a_pool_the_backend_launches_still_names_that_replica_on_a_cluster()
    {
        poolFacts.Pools.Add(ConnectingPool("garage"));
        poolFacts.HostedHere.Add("garage");
        reports.Set(Report(Own, pools: [new PoolNotConnectedStatus("default", T0.AddMinutes(-5), 1)]));

        await PassAfterTheFirstDialWindow();

        PoolAlert("default")!.Payload.Message.Should().StartWith("The pool 'default' is not available on reeve-0: ");
    }

    [Fact]
    public async Task An_unclustered_backend_reads_no_pool_facts_and_keeps_its_own_entries()
    {
        reports.Clustered = false;
        poolFacts.Pools.Add(ConnectingPool("garage"));
        reports.Set(Report(Own, pools: [new PoolNotConnectedStatus("garage", T0.AddMinutes(-5), 3)]));

        await Pass();

        poolFacts.Reads.Should().Be(0);
        PoolAlert("garage")!.Payload.Message.Should().StartWith("The pool 'garage' is not available on reeve-0: ");
    }

    [Fact]
    public async Task A_pass_whose_pool_facts_cannot_be_read_is_skipped_and_clears_nothing()
    {
        poolFacts.Pools.Add(ConnectingPool("garage"));
        reports.Set(Report(Own));
        await PassAfterTheFirstDialWindow();
        poolFacts.Unreadable = true;
        poolFacts.Pools.Clear();

        var result = await Pass();

        result.Skipped.Should().BeTrue();
        PoolAlert("garage")!.State.Should().Be(AlertState.Open);
    }

    [Fact]
    public async Task A_pool_away_on_one_of_three_replicas_names_that_replica_only()
    {
        reports.Set(Report(Own, pools: [new PoolNotConnectedStatus("garage", T0.AddMinutes(-5), 2)]));
        reports.Set(Report("reeve-1"));
        reports.Set(Report("reeve-2"));

        await Pass();

        var garage = PoolAlert("garage")!;
        garage.Payload.Message.Should().Be("The pool 'garage' is not available on reeve-0: it was last available until 2026-10-09 07:55:00Z. Plugin instances waiting for it: 2.");
        garage.Payload.MetadataJson.Should().Be("""{"replicas":["reeve-0"],"poolId":"garage"}""");
    }

    [Fact]
    public async Task A_pool_away_on_two_replicas_names_both_and_the_latest_time_either_had_it()
    {
        reports.Set(Report(Own, pools: [new PoolNotConnectedStatus("garage", T0.AddMinutes(-5), 2)]));
        reports.Set(Report("reeve-1", pools: [new PoolNotConnectedStatus("garage", null, 4)]));

        await Pass();

        var garage = PoolAlert("garage")!;
        garage.Payload.Message.Should().Be("The pool 'garage' is not available on reeve-0, reeve-1: it was last available until 2026-10-09 07:55:00Z. Plugin instances waiting for it: 4.");
        garage.Payload.MetadataJson.Should().Be("""{"replicas":["reeve-0","reeve-1"],"poolId":"garage","lostEverywhere":true}""");
    }

    [Fact]
    public async Task A_pool_away_on_two_replicas_that_both_had_it_says_the_later_of_the_two_times()
    {
        reports.Set(Report(Own, pools: [new PoolNotConnectedStatus("garage", T0.AddMinutes(-5), 2)]));
        reports.Set(Report("reeve-1", pools: [new PoolNotConnectedStatus("garage", T0.AddMinutes(-2), 1)]));

        await Pass();

        PoolAlert("garage")!.Payload.Message.Should().Be("The pool 'garage' is not available on reeve-0, reeve-1: it was last available until 2026-10-09 07:58:00Z. Plugin instances waiting for it: 2.");
    }

    [Fact]
    public async Task A_pool_that_no_replica_ever_had_says_it_has_not_been_available_since_the_backend_started()
    {
        reports.Set(Report(Own, pools: [new PoolNotConnectedStatus("garage", null, 1)]));
        reports.Set(Report("reeve-1", pools: [new PoolNotConnectedStatus("garage", null, 1)]));

        await Pass();

        PoolAlert("garage")!.Payload.Message.Should().Be("The pool 'garage' is not available on reeve-0, reeve-1: it has not been available since the backend started. Plugin instances waiting for it: 1.");
    }

    [Fact]
    public async Task The_pool_alert_clears_at_the_first_pass_whose_report_no_longer_lists_the_pool()
    {
        reports.Set(Report(Own, pools: [new PoolNotConnectedStatus("garage", T0, 2)]));
        await Pass();
        PoolAlert("garage")!.State.Should().Be(AlertState.Open);

        reports.Set(Report(Own));
        await Pass();

        PoolAlert("garage")!.State.Should().Be(AlertState.Resolved);
    }

    [Fact]
    public async Task The_pool_alert_stays_while_a_replica_is_silent()
    {
        reports.Set(Report(Own, pools: [new PoolNotConnectedStatus("garage", T0, 2)]));
        reports.Set(Report("reeve-1"));
        await Pass();
        reports.Expire("reeve-1");
        reports.Set(Report(Own));

        await PassFor(TimeSpan.FromMinutes(10));

        PoolAlert("garage")!.State.Should().Be(AlertState.Open);
    }

    [Fact]
    public async Task A_report_without_the_member_raises_no_pool_alert_and_clears_none()
    {
        reports.Set(Report(Own, poolsKnown: false));
        await Pass();
        alerts.OpenCount("plugin.pool_not_connected").Should().Be(0);

        reports.Set(Report(Own, pools: [new PoolNotConnectedStatus("garage", T0, 2)]));
        await Pass();
        reports.Set(Report(Own, poolsKnown: false));
        await Pass();

        PoolAlert("garage")!.State.Should().Be(AlertState.Open);
    }

    [Fact]
    public async Task A_plugin_instance_named_like_a_placeholder_keeps_its_name_in_the_alert()
    {
        names[Matter] = "{replicas} bridge";
        reports.Set(Report(Own, faulted: [Fault(Matter, "no module")]));

        await Pass();

        LoadFault(Matter)!.Payload.Message.Should().Be("'{replicas} bridge' failed to start on reeve-0: no module.");
    }

    [Fact]
    public async Task One_plugin_faulted_on_two_replicas_is_one_alert_naming_both()
    {
        reports.Set(Report(Own, faulted: [Fault(Matter)]));
        reports.Set(Report("reeve-1", faulted: [Fault(Matter)]));

        await Pass();

        alerts.OpenCount("plugin.load_fault").Should().Be(1);
        LoadFault(Matter)!.Payload.Message.Should().StartWith("'Matter' failed to start on reeve-0, reeve-1:");
    }

    [Fact]
    public async Task An_alert_stays_open_while_any_current_report_still_shows_the_fault_and_resolves_when_none_does()
    {
        reports.Set(Report(Own, faulted: [Fault(Matter)]));
        reports.Set(Report("reeve-1", faulted: [Fault(Matter)]));
        await Pass();

        reports.Set(Report(Own));
        await Pass();
        LoadFault(Matter)!.State.Should().Be(AlertState.Open);
        LoadFault(Matter)!.Payload.Message.Should().Contain("on reeve-1:").And.NotContain("reeve-0");

        reports.Set(Report("reeve-1"));
        await Pass();
        LoadFault(Matter)!.State.Should().Be(AlertState.Resolved);
    }

    [Fact]
    public async Task Passes_over_unchanged_reports_leave_one_occurrence_and_no_second_row()
    {
        reports.Set(Report(Own, faulted: [Fault(Matter)]));

        for (var i = 0; i < 3; i++)
        {
            alerts.Now += TimeSpan.FromSeconds(30);
            await Pass();
        }

        alerts.RowCount.Should().Be(1);
        var alert = LoadFault(Matter)!;
        alert.Occurrence.Should().Be(1);
        alert.OccurrenceCount.Should().Be(1);
    }

    [Fact]
    public async Task A_fault_that_comes_back_after_resolving_is_a_new_occurrence_of_the_same_row()
    {
        reports.Set(Report(Own, faulted: [Fault(Matter)]));
        await Pass();
        reports.Set(Report(Own));
        await Pass();

        reports.Set(Report(Own, faulted: [Fault(Matter)]));
        await Pass();

        alerts.RowCount.Should().Be(1);
        var alert = LoadFault(Matter)!;
        alert.State.Should().Be(AlertState.Open);
        alert.Occurrence.Should().Be(2);
    }

    [Fact]
    public async Task A_replica_whose_report_expired_no_longer_holds_an_alert_open_but_the_others_still_do()
    {
        reports.Set(Report(Own));
        reports.Set(Report("reeve-1", faulted: [Fault(Matter)]));
        reports.Set(Report("reeve-2", faulted: [Fault(Matter)]));
        await Pass();

        reports.Expire("reeve-2");
        await Pass();
        LoadFault(Matter)!.State.Should().Be(AlertState.Open);
        LoadFault(Matter)!.Payload.Message.Should().Contain("on reeve-1:").And.NotContain("reeve-2");

        reports.Expire("reeve-1");
        await PassFor(TimeSpan.FromMinutes(10));
        LoadFault(Matter)!.State.Should().Be(AlertState.Open);

        reports.Leave("reeve-1");
        reports.Leave("reeve-2");
        alerts.Now += TimeSpan.FromHours(25);
        await Pass();
        LoadFault(Matter)!.State.Should().Be(AlertState.Resolved);
    }

    [Fact]
    public async Task A_pass_that_cannot_read_the_store_changes_nothing()
    {
        reports.Set(Report(Own, faulted: [Fault(Matter)]));
        await Pass();
        var before = LoadFault(Matter)!;

        reports.Unreachable = true;
        reports.Set(Report(Own, faulted: [Fault(Esphome)]));
        var result = await Pass();

        result.Skipped.Should().BeTrue();
        LoadFault(Matter).Should().Be(before);
        LoadFault(Esphome).Should().BeNull();
    }

    [Fact]
    public async Task A_pass_that_cannot_find_the_reading_replicas_own_report_clears_nothing_but_still_raises_what_peers_show()
    {
        reports.Set(Report(Own, faulted: [Fault(Matter)]));
        await Pass();

        reports.Expire(Own);
        reports.Set(Report("reeve-1", faulted: [Fault(Esphome)]));
        await Pass();
        alerts.Now += TimeSpan.FromHours(30);
        var result = await Pass();

        result.Skipped.Should().BeFalse();
        LoadFault(Matter)!.State.Should().Be(AlertState.Open);
        LoadFault(Esphome)!.State.Should().Be(AlertState.Open);
    }

    [Fact]
    public async Task The_reading_replica_is_never_given_up_however_long_its_own_report_stays_missing()
    {
        reports.Set(Report(Own, faulted: [Fault(Matter)]));
        reports.Set(Report("reeve-1"));
        await Pass();

        reports.Expire(Own);
        await PassFor(TimeSpan.FromHours(30));

        LoadFault(Matter)!.State.Should().Be(AlertState.Open);
    }

    [Fact]
    public async Task A_plugin_waiting_for_a_secret_is_not_also_reported_as_a_load_fault()
    {
        reports.Set(Report(Own, waiting: [new SecretWaitStatus(Matter, "Waiting for secret reference 'ref:x'.")]));

        await Pass();

        alerts.OpenCount("plugin.load_fault").Should().Be(0);
    }

    [Fact]
    public async Task A_fault_of_a_plugin_instance_that_no_longer_exists_raises_nothing_and_closes_an_open_alert()
    {
        reports.Set(Report(Own, faulted: [Fault(Matter)]));
        await Pass();

        names.Remove(Matter);
        await Pass();

        LoadFault(Matter)!.State.Should().Be(AlertState.Resolved);
    }

    [Fact]
    public async Task An_unhealthy_secret_provider_raises_an_alert_per_provider_and_clears_when_it_recovers()
    {
        reports.Set(Report(Own, providers:
        [
            new SecretProviderStatus("vault", "degraded", "timed out", T0),
            new SecretProviderStatus("file", SecretProviderStatus.Healthy, null, T0),
        ]));
        reports.Set(Report("reeve-1", providers: [new SecretProviderStatus("vault", "degraded", "refused", T0)]));

        await Pass();

        alerts.OpenCount("secrets.provider_unhealthy").Should().Be(1);
        var alert = Alert("secrets.provider_unhealthy", ("providerId", "vault"))!;
        alert.Severity.Should().Be(IssueSeverity.Error);
        alert.Payload.Message.Should().StartWith("Secret provider 'vault' is unhealthy on reeve-0, reeve-1:")
            .And.Contain("timed out").And.Contain("refused");

        reports.Set(Report(Own, providers: [new SecretProviderStatus("vault", SecretProviderStatus.Healthy, null, T0)]));
        reports.Set(Report("reeve-1", providers: [new SecretProviderStatus("vault", SecretProviderStatus.Healthy, null, T0)]));
        await Pass();
        Alert("secrets.provider_unhealthy", ("providerId", "vault"))!.State.Should().Be(AlertState.Resolved);
    }

    [Fact]
    public async Task Unresolved_secret_references_raise_one_alert_and_clear_at_zero()
    {
        reports.Set(Report(Own, unresolved: 3));
        reports.Set(Report("reeve-1", unresolved: 2));
        await Pass();

        var alert = Alert("secrets.references_unresolved")!;
        alert.Severity.Should().Be(IssueSeverity.Warning);
        alert.Payload.Message.Should().Be("3 secret references do not resolve.");

        reports.Set(Report(Own, unresolved: 0, scannedAt: T0.AddMinutes(1)));
        reports.Set(Report("reeve-1", unresolved: 0, scannedAt: T0.AddMinutes(1)));
        await Pass();
        Alert("secrets.references_unresolved")!.State.Should().Be(AlertState.Resolved);
    }

    [Fact]
    public async Task A_replica_whose_reference_scan_failed_neither_raises_nor_clears_on_its_own()
    {
        reports.Set(Report(Own, unresolved: null));
        await Pass();
        alerts.OpenCount("secrets.references_unresolved").Should().Be(0);

        reports.Set(Report(Own, unresolved: 4));
        reports.Set(Report("reeve-1", unresolved: null));
        await Pass();
        Alert("secrets.references_unresolved")!.State.Should().Be(AlertState.Open);
    }

    [Fact]
    public async Task A_replica_in_safe_mode_raises_a_critical_alert_for_that_replica_only()
    {
        reports.Set(Report(Own));
        reports.Set(Report("reeve-1", safeMode: true, safeReason: "3 consecutive boot failures"));

        await Pass();

        alerts.OpenCount("cluster.safe_mode").Should().Be(1);
        var alert = Alert("cluster.safe_mode", ("replica", "reeve-1"))!;
        alert.Severity.Should().Be(IssueSeverity.Critical);
        alert.Payload.Message.Should().Be("Replica reeve-1 is in safe mode: 3 consecutive boot failures.");

        reports.Set(Report("reeve-1"));
        await Pass();
        Alert("cluster.safe_mode", ("replica", "reeve-1"))!.State.Should().Be(AlertState.Resolved);
    }

    [Fact]
    public async Task An_alert_stores_the_replicas_it_concerns_and_what_else_its_kind_records_as_one_json_object()
    {
        reports.Set(Report(Own, faulted: [Fault(Matter)], safeMode: true, safeReason: "bad disk",
            providers: [new SecretProviderStatus("vault", "degraded", "timed out", T0)],
            awaitingRestart: [new ManagedConfigurationError("egress", "restart to apply", T0)], unresolved: 2));
        reports.Set(Report("reeve-1", providers: [new SecretProviderStatus("vault", "degraded", "refused", T0)]));
        reports.Record("reeve-2", alerts.Now - TimeSpan.FromMinutes(1), BootRefusal.ReasonPrefix + Refusal);

        await Pass();

        Alert("plugin.load_fault", ("pluginInstanceId", Matter.ToString("D")))!.Payload.MetadataJson
            .Should().Be("""{"replicas":["reeve-0"],"pluginTypeId":"matter"}""");
        Alert("secrets.provider_unhealthy", ("providerId", "vault"))!.Payload.MetadataJson
            .Should().Be("""{"replicas":["reeve-0","reeve-1"]}""");
        Alert("secrets.references_unresolved")!.Payload.MetadataJson
            .Should().Be("""{"replicas":["reeve-0"],"raisedAtUtc":"2026-10-09T08:00:00+00:00"}""");
        Alert("cluster.safe_mode", ("replica", Own))!.Payload.MetadataJson
            .Should().Be("""{"replicas":["reeve-0"]}""");
        Alert("configuration.pending", ("feature", "egress"), ("replica", Own))!.Payload.MetadataJson
            .Should().Be("""{"replicas":["reeve-0"]}""");
        Alert("cluster.start_refused", ("replica", "reeve-2"))!.Payload.MetadataJson
            .Should().Be("""{"replicas":["reeve-2"],"refusedAtUtc":"2026-10-09T07:59:00+00:00"}""");
    }

    [Fact]
    public async Task A_configuration_alert_stores_its_replica()
    {
        reports.Set(Report(Own, configuration: [Refused("egress", "bad")]));

        await Pass();

        ConfigurationAlert("egress", Own)!.Payload.MetadataJson.Should().Be("""{"replicas":["reeve-0"]}""");
    }

    private const string Refusal = "Replica 'reeve-0' runs 1.0.0 (active) and holds a lease; this build, 2.0.0, runs beside itself only.";

    private AlertRecord? Refused(string replica) => Alert("cluster.start_refused", ("replica", replica));

    [Fact]
    public async Task A_recent_refusal_raises_one_warning_naming_the_replica_and_the_reason_without_the_prefix()
    {
        reports.Set(Report(Own));
        reports.Record("reeve-1", alerts.Now - TimeSpan.FromMinutes(1), BootRefusal.ReasonPrefix + Refusal);

        await Pass();
        await Pass();

        alerts.OpenCount("cluster.start_refused").Should().Be(1);
        var alert = Refused("reeve-1")!;
        alert.Severity.Should().Be(IssueSeverity.Warning);
        alert.Payload.Message.Should().Be($"Replica reeve-1 was refused at start-up: {Refusal.TrimEnd('.')}.").And.NotContain(BootRefusal.ReasonPrefix);
    }

    [Fact]
    public async Task A_refusal_recorded_for_a_replica_that_is_running_raises_nothing()
    {
        reports.Set(Report(Own));
        reports.Set(Report("reeve-1"));
        reports.Record("reeve-1", alerts.Now - TimeSpan.FromMinutes(1), BootRefusal.ReasonPrefix + Refusal);

        await Pass();

        alerts.OpenCount("cluster.start_refused").Should().Be(0);
    }

    [Fact]
    public async Task A_refusal_older_than_the_recent_bound_raises_nothing()
    {
        reports.Set(Report(Own));
        reports.Record("reeve-1", alerts.Now - BootRefusal.RecentFor - TimeSpan.FromMinutes(1), BootRefusal.ReasonPrefix + Refusal);

        await Pass();

        alerts.OpenCount("cluster.start_refused").Should().Be(0);
    }

    [Fact]
    public async Task A_refusal_alert_clears_when_the_refused_replica_serves_even_before_it_reports()
    {
        reports.Set(Report(Own));
        reports.Record("reeve-1", alerts.Now - TimeSpan.FromMinutes(1), BootRefusal.ReasonPrefix + Refusal);
        await Pass();
        Refused("reeve-1")!.State.Should().Be(AlertState.Open);

        alerts.Now += TimeSpan.FromSeconds(30);
        reports.Serve("reeve-1", alerts.Now);
        await Pass();

        Refused("reeve-1")!.State.Should().Be(AlertState.Resolved);
    }

    [Fact]
    public async Task A_refusal_alert_clears_once_retries_stop_while_the_refused_replica_is_still_silent()
    {
        reports.Set(Report(Own));
        reports.Record("reeve-1", alerts.Now, BootRefusal.ReasonPrefix + Refusal);
        await Pass();

        await PassFor(BootRefusal.RecentFor + TimeSpan.FromMinutes(1));

        Refused("reeve-1")!.State.Should().Be(AlertState.Resolved);
    }

    [Fact]
    public async Task A_boot_failure_after_a_refusal_replaces_the_refusal_alert()
    {
        reports.Set(Report(Own));
        reports.Record("reeve-1", alerts.Now - TimeSpan.FromMinutes(2), BootRefusal.ReasonPrefix + Refusal);
        await Pass();

        reports.Record("reeve-1", alerts.Now - TimeSpan.FromMinutes(1), "InvalidOperationException: database unavailable");
        await Pass();

        Refused("reeve-1")!.State.Should().Be(AlertState.Resolved);
    }

    [Fact]
    public async Task Each_refused_replica_has_its_own_alert()
    {
        reports.Set(Report(Own));
        reports.Record("reeve-1", alerts.Now - TimeSpan.FromMinutes(1), BootRefusal.ReasonPrefix + Refusal);
        reports.Record("reeve-2", alerts.Now - TimeSpan.FromMinutes(1), BootRefusal.ReasonPrefix + Refusal);

        await Pass();

        alerts.OpenCount("cluster.start_refused").Should().Be(2);
    }

    [Fact]
    public async Task Alerts_of_other_kinds_are_left_alone()
    {
        alerts.SeedOpen("plugin.issue", new Dictionary<string, string> { ["pluginInstanceId"] = Matter.ToString("D"), ["code"] = "x" });
        reports.Set(Report(Own));

        await Pass();

        alerts.OpenCount("plugin.issue").Should().Be(1);
    }

    [Fact]
    public async Task One_alert_that_cannot_be_written_does_not_stop_the_others()
    {
        reports.Set(Report(Own, faulted: [Fault(Matter), Fault(Esphome)]));
        alerts.FailRaiseFor = Matter;

        await Pass();

        LoadFault(Esphome)!.State.Should().Be(AlertState.Open);
    }

    [Fact]
    public async Task An_unknown_reference_count_keeps_the_alert_as_it_is()
    {
        reports.Set(Report(Own, unresolved: 4));
        await Pass();
        Alert("secrets.references_unresolved")!.State.Should().Be(AlertState.Open);

        reports.Set(Report(Own, unresolved: null));
        await Pass();

        Alert("secrets.references_unresolved")!.State.Should().Be(AlertState.Open);
        Alert("secrets.references_unresolved")!.Occurrence.Should().Be(1);
    }

    [Fact]
    public async Task The_most_recent_reference_scan_decides_not_the_highest_count()
    {
        reports.Set(Report(Own, unresolved: 4, scannedAt: T0));
        reports.Set(Report("reeve-1", unresolved: 4, scannedAt: T0));
        await Pass();

        reports.Set(Report(Own, unresolved: 4, scannedAt: T0));
        reports.Set(Report("reeve-1", unresolved: 0, scannedAt: T0.AddMinutes(10)));
        await Pass();

        Alert("secrets.references_unresolved")!.State.Should().Be(AlertState.Resolved);
    }

    [Fact]
    public async Task A_replica_that_restarts_and_does_not_know_its_count_yet_does_not_let_an_older_scan_clear_the_alert()
    {
        reports.Set(Report(Own, unresolved: 0, scannedAt: T0));
        reports.Set(Report("reeve-1", unresolved: 3, scannedAt: T0.AddMinutes(10)));
        await Pass();
        Alert("secrets.references_unresolved")!.State.Should().Be(AlertState.Open);

        reports.Set(Report("reeve-1", unresolved: null, scannedAt: null));
        alerts.Now += TimeSpan.FromSeconds(30);
        await Pass();

        Alert("secrets.references_unresolved")!.State.Should().Be(AlertState.Open);
        Alert("secrets.references_unresolved")!.Occurrence.Should().Be(1);

        reports.Set(Report("reeve-1", unresolved: 0, scannedAt: T0.AddMinutes(20)));
        alerts.Now += TimeSpan.FromSeconds(30);
        await Pass();
        Alert("secrets.references_unresolved")!.State.Should().Be(AlertState.Resolved);
    }

    [Fact]
    public async Task A_reference_alert_is_not_cleared_by_older_zero_scans_when_the_replica_with_the_newest_scan_is_gone()
    {
        reports.Set(Report(Own, unresolved: 0, scannedAt: T0));
        reports.Set(Report("reeve-1", unresolved: 3, scannedAt: T0.AddMinutes(10)));
        alerts.Now = T0.AddMinutes(11);
        await Pass();
        Alert("secrets.references_unresolved")!.State.Should().Be(AlertState.Open);

        reports.Leave("reeve-1");
        await PassFor(TimeSpan.FromMinutes(3));

        Alert("secrets.references_unresolved")!.State.Should().Be(AlertState.Open);
        Alert("secrets.references_unresolved")!.Occurrence.Should().Be(1);

        alerts.Now += TimeSpan.FromHours(25);
        reports.Set(Report(Own, unresolved: 0, scannedAt: alerts.Now));
        await Pass();
        Alert("secrets.references_unresolved")!.State.Should().Be(AlertState.Resolved);
    }

    [Fact]
    public async Task A_zero_scan_that_finished_before_the_alert_was_raised_does_not_clear_it_and_a_later_one_does()
    {
        reports.Set(Report(Own, unresolved: 3, scannedAt: T0));
        alerts.Now = T0.AddMinutes(1);
        await Pass();

        reports.Set(Report(Own, unresolved: 0, scannedAt: T0.AddSeconds(30)));
        alerts.Now = T0.AddMinutes(2);
        await Pass();
        Alert("secrets.references_unresolved")!.State.Should().Be(AlertState.Open);

        reports.Set(Report(Own, unresolved: 0, scannedAt: T0.AddMinutes(1).AddSeconds(1)));
        await Pass();
        Alert("secrets.references_unresolved")!.State.Should().Be(AlertState.Resolved);
    }

    [Fact]
    public async Task A_replica_that_does_not_know_its_count_holds_the_alert_even_when_another_replica_shows_a_newer_zero()
    {
        reports.Set(Report(Own, unresolved: 3, scannedAt: T0));
        reports.Set(Report("reeve-1", unresolved: 3, scannedAt: T0));
        alerts.Now = T0.AddMinutes(1);
        await Pass();

        reports.Set(Report(Own, unresolved: 0, scannedAt: T0.AddMinutes(2)));
        reports.Set(Report("reeve-1", unresolved: null, scannedAt: null));
        alerts.Now = T0.AddMinutes(3);
        await Pass();
        Alert("secrets.references_unresolved")!.State.Should().Be(AlertState.Open);

        reports.Set(Report("reeve-1", unresolved: 0, scannedAt: T0.AddMinutes(3)));
        await Pass();
        Alert("secrets.references_unresolved")!.State.Should().Be(AlertState.Resolved);
    }

    [Fact]
    public async Task A_reference_alert_keeps_its_raise_time_through_the_passes_that_refresh_it()
    {
        reports.Set(Report(Own, unresolved: 3, scannedAt: T0));
        alerts.Now = T0.AddMinutes(1);
        await Pass();
        alerts.Now = T0.AddMinutes(5);
        await Pass();

        reports.Set(Report(Own, unresolved: 0, scannedAt: T0.AddMinutes(4).AddSeconds(50)));
        alerts.Now = T0.AddMinutes(5).AddSeconds(30);
        await Pass();

        Alert("secrets.references_unresolved")!.State.Should().Be(AlertState.Resolved);
    }

    [Fact]
    public async Task A_peer_that_has_not_reported_again_after_a_status_gap_keeps_its_alerts_open()
    {
        reports.Set(Report(Own));
        reports.Set(Report("reeve-1", faulted: [Fault(Matter)], safeMode: true, safeReason: "boot failures"));
        await Pass();

        reports.Expire("reeve-1");
        alerts.Now += TimeSpan.FromSeconds(30);
        await Pass();
        alerts.Now += TimeSpan.FromSeconds(30);
        await Pass();

        LoadFault(Matter)!.State.Should().Be(AlertState.Open);
        Alert("cluster.safe_mode", ("replica", "reeve-1"))!.State.Should().Be(AlertState.Open);
    }

    [Fact]
    public async Task A_peer_that_reports_again_and_no_longer_shows_the_fault_resolves_it_after_a_silence()
    {
        reports.Set(Report(Own));
        reports.Set(Report("reeve-1", faulted: [Fault(Matter)]));
        await Pass();
        reports.Expire("reeve-1");
        alerts.Now += TimeSpan.FromSeconds(30);
        await Pass();

        reports.Set(Report("reeve-1"));
        alerts.Now += TimeSpan.FromSeconds(30);
        await Pass();

        LoadFault(Matter)!.State.Should().Be(AlertState.Resolved);
    }

    [Fact]
    public async Task A_replica_silent_for_ten_minutes_is_still_expected_and_keeps_holding_the_clear()
    {
        reports.Set(Report(Own));
        reports.Set(Report("reeve-1", faulted: [Fault(Matter)]));
        await Pass();
        reports.Expire("reeve-1");
        reports.Set(Report(Own));

        await PassFor(TimeSpan.FromMinutes(10));

        LoadFault(Matter)!.State.Should().Be(AlertState.Open);
    }

    [Fact]
    public async Task A_replica_that_drains_for_a_restart_does_not_get_its_alerts_cleared_and_raised_again()
    {
        reports.Set(Report(Own));
        reports.Set(Report("reeve-1", faulted: [Fault(Matter)], safeMode: true, safeReason: "boot failures"));
        await Pass();
        var fault = LoadFault(Matter)!;
        var safe = Alert("cluster.safe_mode", ("replica", "reeve-1"))!;

        reports.Leave("reeve-1");
        await PassFor(TimeSpan.FromMinutes(5));
        LoadFault(Matter)!.State.Should().Be(AlertState.Open);
        Alert("cluster.safe_mode", ("replica", "reeve-1"))!.State.Should().Be(AlertState.Open);

        reports.Set(Report("reeve-1", faulted: [Fault(Matter)], safeMode: true, safeReason: "boot failures"));
        await Pass();
        LoadFault(Matter)!.Occurrence.Should().Be(fault.Occurrence);
        Alert("cluster.safe_mode", ("replica", "reeve-1"))!.Occurrence.Should().Be(safe.Occurrence);
    }

    [Fact]
    public async Task A_replica_last_seen_live_twenty_five_hours_ago_is_history_and_stops_holding_clears_back()
    {
        reports.Set(Report(Own));
        reports.Set(Report("reeve-1", faulted: [Fault(Matter)]));
        await Pass();
        reports.Leave("reeve-1");
        reports.Set(Report(Own));
        await Pass();
        LoadFault(Matter)!.State.Should().Be(AlertState.Open);

        alerts.Now += TimeSpan.FromHours(25);
        await Pass();

        LoadFault(Matter)!.State.Should().Be(AlertState.Resolved);
    }

    [Fact]
    public async Task A_boot_state_row_of_a_replica_that_left_never_holds_a_clear_back()
    {
        reports.HistoryIds.Add("reeve-backend-57bc65cf7-rfpdw");
        reports.Set(Report(Own, faulted: [Fault(Matter)]));
        await Pass();
        LoadFault(Matter)!.State.Should().Be(AlertState.Open);

        reports.Set(Report(Own));
        await Pass();

        LoadFault(Matter)!.State.Should().Be(AlertState.Resolved);
    }

    [Fact]
    public async Task A_report_that_does_not_know_its_plugin_faults_yet_does_not_clear_a_fault()
    {
        reports.Set(Report(Own, faulted: [Fault(Matter)]));
        await Pass();

        reports.Set(Report(Own, pluginsKnown: false));
        await Pass();
        LoadFault(Matter)!.State.Should().Be(AlertState.Open);

        reports.Set(Report(Own, pluginsKnown: true));
        await Pass();
        LoadFault(Matter)!.State.Should().Be(AlertState.Resolved);
    }

    [Fact]
    public async Task A_report_whose_provider_health_is_not_known_yet_does_not_clear_a_provider_alert()
    {
        reports.Set(Report(Own, providers: [new SecretProviderStatus("vault", "degraded", "timed out", T0)]));
        await Pass();

        reports.Set(Report(Own, providersKnown: false));
        await Pass();
        Alert("secrets.provider_unhealthy", ("providerId", "vault"))!.State.Should().Be(AlertState.Open);

        reports.Set(Report(Own, providers: [new SecretProviderStatus("vault", SecretProviderStatus.Healthy, null, T0)]));
        await Pass();
        Alert("secrets.provider_unhealthy", ("providerId", "vault"))!.State.Should().Be(AlertState.Resolved);
    }

    [Fact]
    public async Task A_clear_that_throws_does_not_stop_the_other_clears()
    {
        reports.Set(Report(Own, faulted: [Fault(Matter), Fault(Esphome)]));
        await Pass();
        alerts.FailNextClear = true;

        reports.Set(Report(Own));
        var result = await Pass();

        result.Skipped.Should().BeFalse();
        alerts.OpenCount("plugin.load_fault").Should().Be(1);
    }

    [Fact]
    public async Task A_message_for_many_replicas_with_distinct_reasons_is_cut_to_the_alert_text_limit()
    {
        reports.Set(Report(Own));
        for (var i = 0; i < 12; i++)
            reports.Set(Report($"reeve-{i + 1}", faulted: [Fault(Matter, new string((char)('a' + i), 400))]));

        await Pass();

        LoadFault(Matter)!.Payload.Message.Length.Should().Be(1900);
    }

    [Fact]
    public async Task A_long_reason_is_cut_before_it_is_joined_with_the_others()
    {
        reports.Set(Report(Own, faulted: [Fault(Matter, new string('x', 5000))]));

        await Pass();

        var message = LoadFault(Matter)!.Payload.Message;
        message.Should().Contain(new string('x', 300)).And.NotContain(new string('x', 301));
    }

    [Fact]
    public async Task A_single_reason_alert_keeps_the_guidance_at_the_end_of_a_long_reason()
    {
        var reason = new string('x', 400) + " Restart this replica to try again.";
        reports.Set(Report(Own, configuration: [Refused("egress", reason)]));

        await Pass();

        ConfigurationAlert("egress", Own)!.Payload.Message.Should().Contain("Restart this replica to try again");
    }

    private static PoolClientFaultStatus Unreachable(string pool, DateTimeOffset since, params string[] gateways) =>
        new(pool, PoolClientFaultKind.GatewayUnreachable, since, gateways);

    private async Task PassAfterTheClientGrace()
    {
        alerts.Now = T0 + PoolClientFaultText.AlertAfter + TimeSpan.FromSeconds(1);
        await Pass();
    }

    [Fact]
    public async Task A_gateway_one_replica_cannot_reach_raises_the_alert_naming_that_gateway_and_that_replica_only()
    {
        poolFacts.Pools.Add(ConnectingPool("garage"));
        poolFacts.HostedHere.Add("garage");
        reports.Set(Report(Own));
        reports.Set(Report("reeve-1", clientFaults: [Unreachable("garage", T0, "10.0.0.7:30000")]));

        await PassAfterTheClientGrace();

        var garage = PoolAlert("garage")!;
        garage.State.Should().Be(AlertState.Open);
        garage.Severity.Should().Be(IssueSeverity.Error);
        garage.Payload.Message.Should().Be("The gateway 10.0.0.7:30000 of pool 'garage' cannot be reached from replica reeve-1.");
        garage.Payload.MetadataJson.Should().Be("""{"replicas":["reeve-1"],"poolId":"garage"}""");
        alerts.OpenCount("plugin.pool_not_connected").Should().Be(1);
    }

    [Fact]
    public async Task The_only_replica_failing_to_reach_a_gateway_marks_the_pool_lost_everywhere_and_a_fault_on_one_of_two_does_not()
    {
        poolFacts.Pools.Add(ConnectingPool("garage"));
        poolFacts.HostedHere.Add("garage");
        reports.Set(Report(Own, clientFaults: [Unreachable("garage", T0, "10.0.0.7:30000")]));

        await PassAfterTheClientGrace();

        PoolAlert("garage")!.Payload.MetadataJson.Should().Be("""{"replicas":["reeve-0"],"poolId":"garage","lostEverywhere":true}""");

        reports.Set(Report("reeve-1"));

        await PassAfterTheClientGrace();

        PoolAlert("garage")!.Payload.MetadataJson.Should().Be("""{"replicas":["reeve-0"],"poolId":"garage"}""");
    }

    [Fact]
    public async Task Replicas_that_both_fail_to_reach_gateways_are_both_named_in_the_one_alert_of_the_pool()
    {
        poolFacts.Pools.Add(ConnectingPool("garage"));
        poolFacts.HostedHere.Add("garage");
        reports.Set(Report(Own, clientFaults: [Unreachable("garage", T0, "10.0.0.7:30000", "10.0.0.8:30000")]));
        reports.Set(Report("reeve-1", clientFaults: [Unreachable("garage", T0, "10.0.0.7:30000")]));

        await PassAfterTheClientGrace();

        PoolAlert("garage")!.Payload.Message.Should().Be(
            "The gateway 10.0.0.7:30000 of pool 'garage' cannot be reached from replica reeve-0. "
            + "The gateway 10.0.0.8:30000 of pool 'garage' cannot be reached from replica reeve-0. "
            + "The gateway 10.0.0.7:30000 of pool 'garage' cannot be reached from replica reeve-1.");
        PoolAlert("garage")!.Payload.MetadataJson.Should().Be("""{"replicas":["reeve-0","reeve-1"],"poolId":"garage","lostEverywhere":true}""");
    }

    [Fact]
    public async Task A_fault_younger_than_the_grace_raises_nothing_and_a_pool_that_needs_no_process_raises_nothing_at_all()
    {
        poolFacts.Pools.Add(ConnectingPool("garage"));
        poolFacts.Pools.Add(ConnectingPool("attic", required: 0));
        poolFacts.HostedHere.Add("garage");
        poolFacts.HostedHere.Add("attic");
        reports.Set(Report(Own, clientFaults: [Unreachable("garage", T0, "10.0.0.7:30000"), Unreachable("attic", T0, "10.0.0.9:30000")]));

        alerts.Now = T0 + PoolClientFaultText.AlertAfter - TimeSpan.FromSeconds(1);
        await Pass();
        PoolAlert("garage").Should().BeNull();

        await PassAfterTheClientGrace();

        PoolAlert("garage")!.State.Should().Be(AlertState.Open);
        PoolAlert("attic").Should().BeNull();
    }

    [Fact]
    public async Task The_alert_resolves_when_the_replica_connects_and_reports_no_fault()
    {
        poolFacts.Pools.Add(ConnectingPool("garage"));
        poolFacts.HostedHere.Add("garage");
        reports.Set(Report(Own, clientFaults: [Unreachable("garage", T0, "10.0.0.7:30000")]));
        await PassAfterTheClientGrace();
        PoolAlert("garage")!.State.Should().Be(AlertState.Open);

        reports.Set(Report(Own));
        await Pass();

        PoolAlert("garage")!.State.Should().Be(AlertState.Resolved);
    }

    [Fact]
    public async Task A_replica_that_does_not_report_its_clients_keeps_the_alert_open()
    {
        poolFacts.Pools.Add(ConnectingPool("garage"));
        poolFacts.HostedHere.Add("garage");
        reports.Set(Report(Own, clientFaults: [Unreachable("garage", T0, "10.0.0.7:30000")]));
        await PassAfterTheClientGrace();

        reports.Set(Report(Own, clientFaultsKnown: false));
        await Pass();

        PoolAlert("garage")!.State.Should().Be(AlertState.Open);
    }

    [Fact]
    public async Task A_pool_of_another_build_raises_the_alert_with_the_build_mismatch_text()
    {
        poolFacts.Pools.Add(ConnectingPool("garage"));
        poolFacts.HostedHere.Add("garage");
        reports.Set(Report(Own, clientFaults: [new PoolClientFaultStatus("garage", PoolClientFaultKind.BuildMismatch, T0, [], null, "1.6.0+abc", "1.5.0+old")]));

        await PassAfterTheClientGrace();

        PoolAlert("garage")!.Payload.Message.Should().Be("Replica reeve-0 refuses pool 'garage': build_mismatch. The pool is build 1.5.0+old, this backend is build 1.6.0+abc.");
    }

    [Fact]
    public async Task A_pool_without_gateway_rows_and_a_client_that_could_not_be_created_say_what_this_replica_found()
    {
        poolFacts.Pools.Add(ConnectingPool("garage"));
        poolFacts.Pools.Add(ConnectingPool("edge"));
        poolFacts.HostedHere.Add("garage");
        poolFacts.HostedHere.Add("edge");
        reports.Set(Report(Own, clientFaults:
        [
            new PoolClientFaultStatus("garage", PoolClientFaultKind.NoGateway, T0, []),
            new PoolClientFaultStatus("edge", PoolClientFaultKind.ClientNotCreated, T0, [], "the authority is expired"),
        ]));

        await PassAfterTheClientGrace();

        PoolAlert("garage")!.Payload.Message.Should().Be("Replica reeve-0 finds no active gateway of pool 'garage'.");
        PoolAlert("edge")!.Payload.Message.Should().Be("Replica reeve-0 could not create the client of pool 'edge': the authority is expired.");
    }

    [Fact]
    public async Task A_fault_kind_this_build_does_not_know_gets_a_generic_sentence_and_does_not_fail_the_pass()
    {
        poolFacts.Pools.Add(ConnectingPool("garage"));
        poolFacts.HostedHere.Add("garage");
        reports.Set(Report(Own, clientFaults: [new PoolClientFaultStatus("garage", (PoolClientFaultKind)99, T0, [])]));

        await PassAfterTheClientGrace();

        PoolAlert("garage")!.Payload.Message.Should().Be("Replica reeve-0 reports a fault of pool 'garage' that this build does not know (kind 99).");
    }

    [Fact]
    public async Task An_unknown_fault_kind_adds_the_reason_when_there_is_one()
    {
        poolFacts.Pools.Add(ConnectingPool("garage"));
        poolFacts.HostedHere.Add("garage");
        reports.Set(Report(Own, clientFaults: [new PoolClientFaultStatus("garage", (PoolClientFaultKind)99, T0, [], "newer text")]));

        await PassAfterTheClientGrace();

        PoolAlert("garage")!.Payload.Message.Should().Be("Replica reeve-0 reports a fault of pool 'garage' that this build does not know (kind 99): newer text.");
    }

    [Fact]
    public async Task A_refused_certificate_is_worded_apart_from_an_unreachable_gateway()
    {
        poolFacts.Pools.Add(ConnectingPool("garage"));
        poolFacts.HostedHere.Add("garage");
        reports.Set(Report(Own, clientFaults: [new PoolClientFaultStatus("garage", PoolClientFaultKind.CertificateRefused, T0, [], "StaleToken (subject pool:garage)")]));

        await PassAfterTheClientGrace();

        PoolAlert("garage")!.Payload.Message.Should().Be("Replica reeve-0 refuses the certificate of a silo of pool 'garage': StaleToken (subject pool:garage).");
    }

    [Fact]
    public async Task An_installation_that_is_not_clustered_raises_the_alert_from_the_client_faults_too()
    {
        reports.Clustered = false;
        poolFacts.Pools.Add(ConnectingPool("garage"));
        reports.Set(Report(Own, clientFaults: [Unreachable("garage", T0, "10.0.0.7:30000")]));

        await PassAfterTheClientGrace();

        PoolAlert("garage")!.Payload.Message.Should().Be("The gateway 10.0.0.7:30000 of pool 'garage' cannot be reached from replica reeve-0.");
    }

    private sealed class FakeReports
    {
        private readonly Dictionary<string, ReplicaStatusReport> live = new(StringComparer.Ordinal);
        private readonly HashSet<string> members = new(StringComparer.Ordinal) { Own };
        private readonly Dictionary<string, DateTimeOffset> lastLive = new(StringComparer.Ordinal);
        private readonly HashSet<string> rows = new(StringComparer.Ordinal) { Own };

        private readonly Dictionary<string, (DateTimeOffset At, string Reason)> failures = new(StringComparer.Ordinal);
        private readonly Dictionary<string, DateTimeOffset> served = new(StringComparer.Ordinal);

        public bool Unreachable { get; set; }
        public bool Clustered { get; set; } = true;
        public HashSet<string> Counted { get; } = new(StringComparer.Ordinal);
        public HashSet<string> HistoryIds { get; } = new(StringComparer.Ordinal);

        public void Set(ReplicaStatusReport report)
        {
            if (Unreachable) return;
            live[report.ReplicaId] = report;
            members.Add(report.ReplicaId);
            rows.Add(report.ReplicaId);
        }

        public void Expire(string replicaId) => live.Remove(replicaId);

        public void Leave(string replicaId)
        {
            live.Remove(replicaId);
            members.Remove(replicaId);
        }

        public void Record(string replicaId, DateTimeOffset at, string storedReason)
        {
            failures[replicaId] = (at, storedReason);
            rows.Add(replicaId);
            lastLive[replicaId] = at;
        }

        public void Serve(string replicaId, DateTimeOffset at)
        {
            served[replicaId] = at;
            members.Add(replicaId);
        }

        public ReplicaRoster Roster(DateTimeOffset now)
        {
            if (Unreachable) throw new InvalidOperationException("the cluster status is unreadable");
            foreach (var id in members) lastLive[id] = now;
            var bootRows = rows.Select(id => new ReplicaBootStateRow(id, 0, served.TryGetValue(id, out var boot) ? boot : T0.AddDays(-99),
                    failures.TryGetValue(id, out var failure) ? failure.At : null, failures.TryGetValue(id, out failure) ? failure.Reason : null,
                    lastLive.TryGetValue(id, out var seen) ? seen : null))
                .Concat(HistoryIds.Select(id => new ReplicaBootStateRow(id, 0, T0.AddDays(-99), null, null))).ToArray();
            return ReplicaRoster.Compose(Own, Clustered, bootRows, members.Select(id => new ReplicaMember(id, "1.0.0", now)).ToArray(),
                live, now, TimeSpan.FromHours(24), hostCounted: Counted);
        }
    }

    private sealed class FakeAlertStore : IAlertRegistry, IOpenAlertReader
    {
        private readonly Dictionary<string, AlertRecord> rows = new(StringComparer.Ordinal);
        public DateTimeOffset Now { get; set; } = T0;
        public Guid? FailRaiseFor { get; set; }
        public bool FailNextClear { get; set; }
        public int RowCount => rows.Count;

        public AlertRecord? Find(string fingerprint) => rows.GetValueOrDefault(fingerprint);

        public int OpenCount(string kind) => rows.Values.Count(r => r.Kind == kind && r.State == AlertState.Open);

        public void SeedOpen(string kind, Dictionary<string, string> parameters) =>
            rows["seed-" + kind] = new AlertRecord(Guid.NewGuid(), "seed-" + kind, kind, parameters, null, IssueSeverity.Error,
                AlertLifecycle.Condition, new AlertPayload("seeded", null, null, null, null), true, AlertState.Open, 1, 1, T0, T0, null, 1, T0,
                null, null, null, null);

        public Task RaiseAsync(AlertRaiseRequest request, int countDelta = 1, CancellationToken cancellationToken = default)
        {
            if (FailRaiseFor is { } id && request.Fingerprint.PluginInstanceId == id) throw new InvalidOperationException("write failed");
            var kind = AlertKindCatalog.All[request.Fingerprint.Kind];
            rows.TryGetValue(request.Fingerprint.Hash, out var current);
            rows[request.Fingerprint.Hash] = AlertTransition.Raise(kind, request.Fingerprint, current, Guid.NewGuid(), request.Severity,
                request.Payload, countDelta, request.RaisedAtUtc, []);
            return Task.CompletedTask;
        }

        public Task<bool> ClearAsync(string fingerprint, DateTimeOffset now, DateTimeOffset? unlessSeenAfter = null,
            CancellationToken cancellationToken = default)
        {
            if (FailNextClear)
            {
                FailNextClear = false;
                throw new InvalidOperationException("write failed");
            }
            if (!rows.TryGetValue(fingerprint, out var current)) return Task.FromResult(false);
            if (AlertTransition.WasSeenAfter(current, unlessSeenAfter)) return Task.FromResult(false);
            rows[fingerprint] = AlertTransition.Clear(current, now, unlessSeenAfter);
            return Task.FromResult(true);
        }

        public Task<bool> ClearRollAsync(string fingerprint, Guid intentId, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            if (!rows.TryGetValue(fingerprint, out var current) || current.Kind != "plugin.roll_incomplete") return Task.FromResult(false);
            if (!RollAlertMetadata.Matches(current.Payload.MetadataJson, intentId)) return Task.FromResult(false);
            rows[fingerprint] = AlertTransition.Clear(current, now);
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<OpenAlertRef>> ListOpenAsync(IReadOnlyCollection<string> kinds, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<OpenAlertRef>>(rows.Values.Where(r => r.State == AlertState.Open && kinds.Contains(r.Kind))
                .Select(r => new OpenAlertRef(r.Fingerprint, r.Kind, r.Parameters, r.Payload.MetadataJson)).ToList());

        public Task<bool> AcknowledgeAsync(string fingerprint, Guid userId, DateTimeOffset now, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> SnoozeAsync(string fingerprint, TimeSpan duration, Guid? userId, string? note, DateTimeOffset now, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> SilenceAsync(string fingerprint, Guid? userId, string? note, DateTimeOffset now, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> RemoveSuppressionAsync(string fingerprint, AlertSuppressionMode mode, DateTimeOffset now, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
