using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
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

    private readonly FixedFleetReports reports = FixedFleetReports.Of((Own, null));
    private readonly FixedPoolAlertFacts poolFacts = new();
    private readonly FakeAlertStore alerts = new();
    private readonly Dictionary<Guid, string> names = new() { [Matter] = "Matter", [Esphome] = "ESPHome" };
    private readonly ISystemClock clock = Substitute.For<ISystemClock>();
    private readonly ReplicaStatusAlertReconciler reconciler;
    private bool alertsLoaded = true;

    public ReplicaStatusAlertReconcilerTests()
    {
        clock.UtcNow.Returns(_ => alerts.Now);
        var instanceNames = Substitute.For<IPluginInstanceNames>();
        instanceNames.ResolveAsync(default!, default).ReturnsForAnyArgs(call =>
            Task.FromResult<IReadOnlyDictionary<Guid, string>>(call.Arg<IReadOnlyCollection<Guid>>()
                .Where(names.ContainsKey).ToDictionary(id => id, id => names[id])));
        reconciler = new ReplicaStatusAlertReconciler(reports, instanceNames, alerts,
            new ComputedConfigView<OpenAlertState>(() => alertsLoaded ? AlertStates.Open(alerts.ListOpen()) : null), poolFacts,
            clock, NullLogger<ReplicaStatusAlertReconciler>.Instance);
    }

    private static ReplicaStatusReport Report(string replica,
        FaultedPluginStatus[]? faulted = null, SecretWaitStatus[]? waiting = null, SecretProviderStatus[]? providers = null,
        int? unresolved = 0, bool pluginsKnown = true, bool providersKnown = true, DateTimeOffset? scannedAt = null,
        ManagedConfigurationError[]? configuration = null, bool configurationKnown = true,
        ManagedConfigurationError[]? awaitingRestart = null, bool awaitingRestartKnown = true,
        PoolClientFaultStatus[]? clientFaults = null, bool clientFaultsKnown = true,
        string[]? failingGroups = null, bool failingGroupsKnown = true, string[]? undecidedGroups = null) =>
        new(replica, "1.0.0", T0, pluginsKnown, faulted ?? [], waiting ?? [], providersKnown, providers ?? [],
            unresolved, scannedAt ?? T0, T0,
            ManagedConfigurationErrors: configurationKnown ? configuration ?? [] : null,
            ManagedConfigurationAwaitingRestart: awaitingRestartKnown ? awaitingRestart ?? [] : null,
            PoolClientFaults: clientFaultsKnown ? clientFaults ?? [] : null,
            FailingConfigurationGroups: failingGroupsKnown ? failingGroups ?? [] : null,
            UndecidedConfigurationGroups: failingGroupsKnown ? undecidedGroups ?? [] : null);

    private AlertRecord? NotLoadedAlert(string group) => Alert("configuration.not_loaded", ("group", group));

    private async Task TwoReplicasOfWhichOneCannotLoad(string group)
    {
        reports.Set(Report(Own));
        reports.Set(Report("reeve-1", failingGroups: [group]));
        await Pass();
    }

    [Fact]
    public async Task A_replica_that_loads_the_group_does_not_close_the_alert_of_one_that_cannot()
    {
        await TwoReplicasOfWhichOneCannotLoad("Access");

        await PassFor(TimeSpan.FromMinutes(5));

        var alert = NotLoadedAlert("Access")!;
        alert.State.Should().Be(AlertState.Open);
        alert.Occurrence.Should().Be(1);
        alert.Payload.Message.Should().Contain("Access").And.Contain("reeve-1").And.NotContain(Own);
        alerts.Raises.Should().Be(1);
    }

    [Fact]
    public async Task A_configuration_alert_closes_once_the_replica_loads_the_group_again()
    {
        await TwoReplicasOfWhichOneCannotLoad("Access");

        reports.Set(Report("reeve-1"));
        await Pass();

        NotLoadedAlert("Access")!.State.Should().Be(AlertState.Resolved);
    }

    [Fact]
    public async Task A_configuration_alert_closes_once_the_replica_in_trouble_leaves()
    {
        await TwoReplicasOfWhichOneCannotLoad("Access");

        reports.Leave("reeve-1");
        await Pass();

        NotLoadedAlert("Access")!.State.Should().Be(AlertState.Resolved);
    }

    [Fact]
    public async Task A_silent_replica_holds_the_configuration_alert_open()
    {
        await TwoReplicasOfWhichOneCannotLoad("Access");

        reports.Silence("reeve-1");
        await Pass();

        NotLoadedAlert("Access")!.State.Should().Be(AlertState.Open);
    }

    [Fact]
    public async Task A_replica_that_does_not_report_the_groups_holds_the_configuration_alert_open()
    {
        await TwoReplicasOfWhichOneCannotLoad("Access");

        reports.Set(Report("reeve-1", failingGroupsKnown: false));
        await Pass();

        NotLoadedAlert("Access")!.State.Should().Be(AlertState.Open);
    }

    [Fact]
    public async Task A_replica_with_one_failed_load_holds_the_alert_of_that_group_without_delaying_others()
    {
        await TwoReplicasOfWhichOneCannotLoad("Access");

        reports.Set(Report("reeve-1", undecidedGroups: ["Access"]));
        reports.Set(Report(Own, failingGroups: ["Helpers"]));
        await Pass();

        NotLoadedAlert("Access")!.State.Should().Be(AlertState.Open);
        NotLoadedAlert("Helpers")!.State.Should().Be(AlertState.Open);
    }

    [Fact]
    public async Task One_failed_load_of_another_group_does_not_hold_a_recovered_alert_open()
    {
        await TwoReplicasOfWhichOneCannotLoad("Access");

        reports.Set(Report("reeve-1", undecidedGroups: ["Helpers"]));
        await Pass();

        NotLoadedAlert("Access")!.State.Should().Be(AlertState.Resolved);
    }

    [Fact]
    public async Task Unreadable_pool_facts_do_not_hold_back_the_configuration_alerts()
    {
        poolFacts.Unreadable = true;
        await TwoReplicasOfWhichOneCannotLoad("Access");
        NotLoadedAlert("Access")!.State.Should().Be(AlertState.Open);

        reports.Set(Report("reeve-1"));
        var result = await Pass();

        result.Should().Be(new ReplicaStatusReconcileResult(true, 0, 1));
        NotLoadedAlert("Access")!.State.Should().Be(AlertState.Resolved);
    }

    [Theory]
    [InlineData("Access", IssueSeverity.Critical)]
    [InlineData("Plugins", IssueSeverity.Critical)]
    [InlineData("Helpers", IssueSeverity.Warning)]
    public async Task The_severity_of_a_configuration_alert_follows_the_group(string group, IssueSeverity severity)
    {
        reports.Set(Report(Own, failingGroups: [group]));

        await Pass();

        NotLoadedAlert(group)!.Severity.Should().Be(severity);
    }

    [Fact]
    public async Task The_configuration_alert_names_every_replica_that_cannot_load_the_group()
    {
        await TwoReplicasOfWhichOneCannotLoad("Helpers");

        reports.Set(Report(Own, failingGroups: ["Helpers"]));
        await Pass();

        var alert = NotLoadedAlert("Helpers")!;
        alert.Payload.Message.Should().Contain($"{Own}, reeve-1");
        alert.Occurrence.Should().Be(1);
        alerts.OpenCount("configuration.not_loaded").Should().Be(1);
    }

    [Theory]
    [InlineData(false, AlertState.Resolved)]
    [InlineData(true, AlertState.Open)]
    public async Task A_standing_configuration_alert_of_the_same_group_is_taken_over(bool stillFailing, AlertState state)
    {
        var kind = AlertKindCatalog.All["configuration.not_loaded"];
        var fingerprint = AlertFingerprint.Create(kind, new Dictionary<string, string?> { ["group"] = "Home" });
        await alerts.RaiseAsync(new AlertRaiseRequest(fingerprint, IssueSeverity.Warning,
            new AlertPayload("Replica reeve-9 cannot load it.", null, null, null, null), T0));
        reports.Set(Report(Own, failingGroups: stillFailing ? ["Home"] : []));

        await Pass();

        var alert = NotLoadedAlert("Home")!;
        alert.State.Should().Be(state);
        alert.Payload.Message.Contains(Own, StringComparison.Ordinal).Should().Be(stillFailing);
    }

    [Fact]
    public async Task A_pass_over_open_alerts_that_are_not_loaded_is_skipped()
    {
        alertsLoaded = false;
        reports.Set(Report(Own, configuration: [Refused("egress", "bad")]));

        var result = await Pass();

        result.Skipped.Should().BeTrue();
        ConfigurationAlert("egress", Own).Should().BeNull();
    }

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
    public async Task An_alert_that_already_stands_with_the_same_text_and_metadata_is_not_raised_again()
    {
        reports.Set(Report(Own, faulted: [Fault(Matter)], providers: [new SecretProviderStatus("vault", "Unhealthy", "sealed", T0)], unresolved: 2,
            configuration: [Refused("egress", "bad")], awaitingRestart: [Refused("workloads", "needs a restart")]));
        var first = await Pass();
        first.Raised.Should().Be(5);

        alerts.Now += TimeSpan.FromSeconds(30);
        var second = await Pass();

        second.Raised.Should().Be(0);
        alerts.Raises.Should().Be(5);
        LoadFault(Matter)!.LastSeenAtUtc.Should().Be(T0);
    }

    [Fact]
    public async Task A_standing_alert_is_raised_again_when_its_text_or_the_replicas_it_names_change()
    {
        reports.Set(Report(Own, faulted: [Fault(Matter, "boom")]));
        await Pass();

        reports.Set(Report(Own, faulted: [Fault(Matter, "no answer")]));
        alerts.Now += TimeSpan.FromSeconds(30);
        (await Pass()).Raised.Should().Be(1);
        LoadFault(Matter)!.Payload.Message.Should().Contain("no answer");

        reports.Set(Report("reeve-1", faulted: [Fault(Matter, "no answer")]));
        alerts.Now += TimeSpan.FromSeconds(30);
        (await Pass()).Raised.Should().Be(1);
        LoadFault(Matter)!.LastSeenAtUtc.Should().Be(alerts.Now);
    }

    [Fact]
    public async Task A_cleared_alert_is_raised_again_when_its_cause_returns_with_the_same_text()
    {
        reports.Set(Report(Own, configuration: [Refused("egress", "bad")]));
        await Pass();
        reports.Set(Report(Own));
        await Pass();
        reports.Set(Report(Own, configuration: [Refused("egress", "bad")]));

        (await Pass()).Raised.Should().Be(1);

        ConfigurationAlert("egress", Own)!.Occurrence.Should().Be(2);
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
    public async Task A_pending_alert_that_names_no_replica_is_left_to_its_own_owner()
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

    private static ConnectingPoolFact ConnectingPool(string id, int required = 1, int replicas = 1, int? active = null) =>
        new(id, required, replicas, required > 0 ? new PoolSilos.Counted(active ?? replicas) : null);

    private AlertRecord? DegradedAlert(string poolId) => Alert("plugin.pool_degraded", ("poolId", poolId));

    private void PoolRuns(int active, int replicas = 3, int required = 1) =>
        poolFacts.Pools[0] = ConnectingPool("garage", required, replicas, active);

    private async Task PassAtOffset(TimeSpan offset)
    {
        alerts.Now = T0 + offset;
        await Pass();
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
    public async Task A_replica_that_does_not_answer_is_no_longer_named_and_holds_the_clear_until_it_leaves()
    {
        reports.Set(Report(Own));
        reports.Set(Report("reeve-1", faulted: [Fault(Matter)]));
        reports.Set(Report("reeve-2", faulted: [Fault(Matter)]));
        await Pass();

        reports.Silence("reeve-2");
        await Pass();
        LoadFault(Matter)!.State.Should().Be(AlertState.Open);
        LoadFault(Matter)!.Payload.Message.Should().Contain("on reeve-1:").And.NotContain("reeve-2");

        reports.Silence("reeve-1");
        await PassFor(TimeSpan.FromMinutes(10));
        LoadFault(Matter)!.State.Should().Be(AlertState.Open);

        reports.Leave("reeve-1");
        reports.Leave("reeve-2");
        await Pass();
        LoadFault(Matter)!.State.Should().Be(AlertState.Resolved);
    }

    [Fact]
    public async Task A_pass_that_cannot_read_the_fleet_changes_nothing()
    {
        reports.Set(Report(Own, faulted: [Fault(Matter)]));
        await Pass();
        var before = LoadFault(Matter)!;

        reports.Set(Report(Own, faulted: [Fault(Esphome)]));
        reports.Failure = new InvalidOperationException("the fleet is unreadable");
        var result = await Pass();

        result.Skipped.Should().BeTrue();
        LoadFault(Matter).Should().Be(before);
        LoadFault(Esphome).Should().BeNull();
    }

    [Fact]
    public async Task A_pass_in_which_one_replica_does_not_answer_clears_nothing_but_still_raises_what_the_others_show()
    {
        reports.Set(Report(Own, faulted: [Fault(Matter)]));
        await Pass();

        reports.Silence(Own);
        reports.Set(Report("reeve-1", faulted: [Fault(Esphome)]));
        await Pass();
        alerts.Now += TimeSpan.FromHours(30);
        var result = await Pass();

        result.Skipped.Should().BeFalse();
        LoadFault(Matter)!.State.Should().Be(AlertState.Open);
        LoadFault(Esphome)!.State.Should().Be(AlertState.Open);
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
    public async Task An_alert_stores_the_replicas_it_concerns_and_what_else_its_kind_records_as_one_json_object()
    {
        reports.Set(Report(Own, faulted: [Fault(Matter)],
            providers: [new SecretProviderStatus("vault", "degraded", "timed out", T0)],
            awaitingRestart: [new ManagedConfigurationError("egress", "restart to apply", T0)], unresolved: 2));
        reports.Set(Report("reeve-1", providers: [new SecretProviderStatus("vault", "degraded", "refused", T0)]));

        await Pass();

        Alert("plugin.load_fault", ("pluginInstanceId", Matter.ToString("D")))!.Payload.MetadataJson
            .Should().Be("""{"replicas":["reeve-0"],"pluginTypeId":"matter"}""");
        Alert("secrets.provider_unhealthy", ("providerId", "vault"))!.Payload.MetadataJson
            .Should().Be("""{"replicas":["reeve-0","reeve-1"]}""");
        Alert("secrets.references_unresolved")!.Payload.MetadataJson
            .Should().Be("""{"replicas":["reeve-0"],"raisedAtUtc":"2026-10-09T08:00:00+00:00"}""");
        Alert("configuration.pending", ("feature", "egress"), ("replica", Own))!.Payload.MetadataJson
            .Should().Be("""{"replicas":["reeve-0"]}""");
    }

    [Fact]
    public async Task A_configuration_alert_stores_its_replica()
    {
        reports.Set(Report(Own, configuration: [Refused("egress", "bad")]));

        await Pass();

        ConfigurationAlert("egress", Own)!.Payload.MetadataJson.Should().Be("""{"replicas":["reeve-0"]}""");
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
    public async Task A_peer_that_does_not_answer_keeps_its_alerts_open()
    {
        reports.Set(Report(Own));
        reports.Set(Report("reeve-1", faulted: [Fault(Matter)]));
        await Pass();

        reports.Silence("reeve-1");
        alerts.Now += TimeSpan.FromSeconds(30);
        await Pass();
        alerts.Now += TimeSpan.FromSeconds(30);
        await Pass();

        LoadFault(Matter)!.State.Should().Be(AlertState.Open);
    }

    [Fact]
    public async Task A_peer_that_reports_again_and_no_longer_shows_the_fault_resolves_it_after_a_silence()
    {
        reports.Set(Report(Own));
        reports.Set(Report("reeve-1", faulted: [Fault(Matter)]));
        await Pass();
        reports.Silence("reeve-1");
        alerts.Now += TimeSpan.FromSeconds(30);
        await Pass();

        reports.Set(Report("reeve-1"));
        alerts.Now += TimeSpan.FromSeconds(30);
        await Pass();

        LoadFault(Matter)!.State.Should().Be(AlertState.Resolved);
    }

    [Fact]
    public async Task A_replica_that_does_not_answer_for_ten_minutes_keeps_holding_the_clear()
    {
        reports.Set(Report(Own));
        reports.Set(Report("reeve-1", faulted: [Fault(Matter)]));
        await Pass();
        reports.Silence("reeve-1");
        reports.Set(Report(Own));

        await PassFor(TimeSpan.FromMinutes(10));

        LoadFault(Matter)!.State.Should().Be(AlertState.Open);
    }

    [Fact]
    public async Task A_replica_that_has_left_the_fleet_does_not_hold_back_the_clearing_of_an_alert()
    {
        reports.Set(Report(Own));
        reports.Set(Report("reeve-1", faulted: [Fault(Matter)],
            providers: [new SecretProviderStatus("vault", "degraded", "timed out", T0)]));
        await Pass();
        reports.Silence("reeve-1");
        await Pass();
        LoadFault(Matter)!.State.Should().Be(AlertState.Open);

        reports.Leave("reeve-1");
        await Pass();

        LoadFault(Matter)!.State.Should().Be(AlertState.Resolved);
        Alert("secrets.provider_unhealthy", ("providerId", "vault"))!.State.Should().Be(AlertState.Resolved);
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
    public async Task A_pool_beside_another_build_for_more_than_ten_minutes_raises_the_pool_alert_with_the_named_mismatch()
    {
        poolFacts.Pools.Add(ConnectingPool("garage"));
        var fault = new PoolClientFaultStatus("garage", PoolClientFaultKind.BuildMismatch, T0, [], null, "1.6.0+new", "1.5.0+old");
        reports.Set(Report(Own, clientFaults: [fault]));

        await PassAfterTheClientGrace();

        PoolAlert("garage")!.Payload.Message.Should().Contain("Pool 'garage' runs build 1.5.0+old beside this replica's build 1.6.0+new for more than 10 minutes");
    }

    private static PoolClientFaultStatus Mismatch(string pool) =>
        new(pool, PoolClientFaultKind.BuildMismatch, T0, [], null, "1.6.0+new", "1.5.0+old");

    private static PoolClientFaultStatus NoGateway(string pool) =>
        new(pool, PoolClientFaultKind.NoGateway, T0, []);

    [Fact]
    public async Task A_build_mismatch_on_every_serving_replica_is_no_loss_and_still_raises_the_alert_with_the_text()
    {
        poolFacts.Pools.Add(ConnectingPool("garage"));
        reports.Set(Report(Own, clientFaults: [Mismatch("garage")]));
        reports.Set(Report("reeve-1", clientFaults: [Mismatch("garage")]));

        await PassAfterTheClientGrace();

        var alert = PoolAlert("garage")!;
        alert.Payload.MetadataJson.Should().NotContain("lostEverywhere");
        alert.Payload.Message.Should().Contain("Pool 'garage' runs build 1.5.0+old");
    }

    [Fact]
    public async Task A_pool_that_every_serving_replica_cannot_reach_is_lost_everywhere()
    {
        poolFacts.Pools.Add(ConnectingPool("garage"));
        reports.Set(Report(Own, clientFaults: [NoGateway("garage")]));
        reports.Set(Report("reeve-1", clientFaults: [NoGateway("garage")]));

        await PassAfterTheClientGrace();

        PoolAlert("garage")!.Payload.MetadataJson.Should().Contain("\"lostEverywhere\":true");
    }

    [Fact]
    public async Task A_mismatch_on_one_replica_and_a_loss_on_the_other_is_not_lost_everywhere_and_the_alert_carries_both_texts()
    {
        poolFacts.Pools.Add(ConnectingPool("garage"));
        reports.Set(Report(Own, clientFaults: [Mismatch("garage")]));
        reports.Set(Report("reeve-1", clientFaults: [NoGateway("garage")]));

        await PassAfterTheClientGrace();

        var alert = PoolAlert("garage")!;
        alert.Payload.MetadataJson.Should().NotContain("lostEverywhere");
        alert.Payload.Message.Should().Contain("runs build 1.5.0+old").And.Contain("finds no active gateway");
    }

    [Fact]
    public async Task A_pool_that_needs_no_process_raises_no_mismatch_alert()
    {
        poolFacts.Pools.Add(ConnectingPool("garage", required: 0));
        reports.Set(Report(Own, clientFaults: [Mismatch("garage")]));

        await PassAfterTheClientGrace();

        PoolAlert("garage").Should().BeNull();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Losing_silos_of_three_for_two_minutes_raises_the_degraded_alert_once_and_not_again_while_it_holds(int active)
    {
        poolFacts.Pools.Add(ConnectingPool("garage", replicas: 3));
        reports.Set(Report(Own));
        await PassAtOffset(TimeSpan.Zero);
        PoolRuns(active);
        await PassAtOffset(TimeSpan.FromSeconds(30));

        await PassAtOffset(TimeSpan.FromSeconds(150));
        DegradedAlert("garage").Should().BeNull();

        await PassAtOffset(TimeSpan.FromSeconds(180));
        var raised = DegradedAlert("garage")!;
        raised.State.Should().Be(AlertState.Open);
        raised.Severity.Should().Be(IssueSeverity.Warning);
        raised.Payload.Message.Should().Be($"Pool 'garage' runs {active} of 3 replicas.");

        await PassFor(TimeSpan.FromMinutes(10));
        var later = DegradedAlert("garage")!;
        later.Id.Should().Be(raised.Id);
        (later.Occurrence, later.OccurrenceCount, later.FirstSeenAtUtc).Should().Be((1, 1, raised.FirstSeenAtUtc));
        alerts.OpenCount("plugin.pool_degraded").Should().Be(1);
    }

    [Fact]
    public async Task The_degraded_alert_clears_at_the_pass_where_the_replica_is_back()
    {
        poolFacts.Pools.Add(ConnectingPool("garage", replicas: 3, active: 1));
        reports.Set(Report(Own));
        await PassAtOffset(TimeSpan.Zero);
        await PassAtOffset(TimeSpan.FromMinutes(3));
        DegradedAlert("garage")!.State.Should().Be(AlertState.Open);

        PoolRuns(active: 3);
        await PassAtOffset(TimeSpan.FromMinutes(3) + TimeSpan.FromSeconds(30));

        DegradedAlert("garage")!.State.Should().Be(AlertState.Resolved);
        alerts.OpenCount("plugin.pool_degraded").Should().Be(0);
    }

    [Fact]
    public async Task A_pool_that_is_short_for_less_than_two_minutes_and_recovers_raises_nothing()
    {
        poolFacts.Pools.Add(ConnectingPool("garage", replicas: 3, active: 1));
        reports.Set(Report(Own));
        await PassAtOffset(TimeSpan.Zero);
        await PassAtOffset(TimeSpan.FromSeconds(90));
        PoolRuns(active: 3);
        await PassAtOffset(TimeSpan.FromSeconds(120));
        PoolRuns(active: 2);
        await PassAtOffset(TimeSpan.FromSeconds(150));
        await PassAtOffset(TimeSpan.FromSeconds(260));

        DegradedAlert("garage").Should().BeNull();
    }

    [Fact]
    public async Task A_pool_that_needs_no_process_raises_neither_pool_alert_however_few_silos_run()
    {
        poolFacts.Pools.Add(ConnectingPool("garage", required: 0, replicas: 3, active: 0));
        reports.Set(Report(Own, clientFaults: [NoGateway("garage")]));
        await PassAtOffset(TimeSpan.Zero);

        await PassAtOffset(PoolClientFaultText.AlertAfter + TimeSpan.FromMinutes(5));

        DegradedAlert("garage").Should().BeNull();
        PoolAlert("garage").Should().BeNull();
    }

    [Fact]
    public async Task A_pool_without_any_active_silo_raises_both_pool_alerts()
    {
        poolFacts.Pools.Add(ConnectingPool("garage", replicas: 3, active: 0));
        reports.Set(Report(Own, clientFaults: [NoGateway("garage")]));
        await PassAtOffset(TimeSpan.Zero);

        await PassAtOffset(PoolClientFaultText.AlertAfter + TimeSpan.FromSeconds(1));

        PoolAlert("garage")!.State.Should().Be(AlertState.Open);
        DegradedAlert("garage")!.Payload.Message.Should().Be("Pool 'garage' runs 0 of 3 replicas.");
    }

    [Fact]
    public async Task A_stopped_pool_raises_one_alert_that_says_it_is_stopped_and_still_counts_as_lost()
    {
        poolFacts.Pools.Add(new ConnectingPoolFact("garage", 1, 3, null) { Stopped = true, StartingInstances = ["Heat pump"] });
        reports.Set(Report(Own, clientFaults: [NoGateway("garage")]));
        reports.Set(Report("reeve-1", clientFaults: [NoGateway("garage")]));
        await PassAtOffset(TimeSpan.Zero);

        await PassAtOffset(PoolClientFaultText.AlertAfter + TimeSpan.FromSeconds(1));

        var alert = PoolAlert("garage")!;
        alert.Payload.Message.Should().Be("The pool 'garage' is stopped, so its plugins do not run and their devices do not answer. Start it in Extensions > Plugins > Pools.");
        alert.Payload.MetadataJson.Should().Contain("\"lostEverywhere\":true");
        alerts.RowCount.Should().Be(1);
    }

    [Fact]
    public async Task Stopping_a_degraded_pool_clears_its_degraded_alert()
    {
        poolFacts.Pools.Add(ConnectingPool("garage", replicas: 3, active: 1));
        reports.Set(Report(Own));
        await PassAtOffset(TimeSpan.Zero);
        await PassAtOffset(TimeSpan.FromMinutes(3));
        alerts.OpenCount("plugin.pool_degraded").Should().Be(1);

        poolFacts.Pools[0] = new ConnectingPoolFact("garage", 1, 3, null) { Stopped = true };
        await PassAtOffset(TimeSpan.FromMinutes(4));

        alerts.OpenCount("plugin.pool_degraded").Should().Be(0);
    }

    [Fact]
    public async Task Both_pool_alerts_list_the_instances_last_seen_starting_in_the_pool()
    {
        poolFacts.Pools.Add(ConnectingPool("garage", replicas: 3, active: 0) with { StartingInstances = ["Garage door", "Heat pump"] });
        reports.Set(Report(Own, clientFaults: [NoGateway("garage")]));
        await PassAtOffset(TimeSpan.Zero);

        await PassAtOffset(PoolClientFaultText.AlertAfter + TimeSpan.FromSeconds(1));

        PoolAlert("garage")!.Payload.Message.Should().EndWith(" Last seen starting there: Garage door, Heat pump.");
        DegradedAlert("garage")!.Payload.Message.Should().Be("Pool 'garage' runs 0 of 3 replicas. Last seen starting there: Garage door, Heat pump.");
    }

    [Fact]
    public async Task A_standing_degraded_alert_survives_a_reconciler_that_has_not_judged_the_pool_yet_and_a_failed_membership_read()
    {
        alerts.SeedOpen("plugin.pool_degraded", new() { ["poolId"] = "garage" });
        poolFacts.Pools.Add(new ConnectingPoolFact("garage", 1, 3, new PoolSilos.Unreadable()));
        reports.Set(Report(Own));

        await PassAtOffset(TimeSpan.Zero);
        await PassAtOffset(TimeSpan.FromMinutes(5));

        alerts.OpenCount("plugin.pool_degraded").Should().Be(1);
    }

    [Fact]
    public async Task A_degraded_alert_of_a_pool_that_no_longer_exists_or_needs_no_process_clears()
    {
        alerts.SeedOpen("plugin.pool_degraded", new() { ["poolId"] = "garage" });
        reports.Set(Report(Own));

        await PassAtOffset(TimeSpan.Zero);

        alerts.OpenCount("plugin.pool_degraded").Should().Be(0);
    }

    [Fact]
    public async Task A_pool_judged_degraded_and_then_deleted_or_set_to_need_no_process_clears_and_is_judged_afresh_when_it_returns()
    {
        poolFacts.Pools.Add(ConnectingPool("garage", replicas: 3, active: 1));
        reports.Set(Report(Own));
        await PassAtOffset(TimeSpan.Zero);
        await PassAtOffset(TimeSpan.FromMinutes(3));
        alerts.OpenCount("plugin.pool_degraded").Should().Be(1);

        PoolRuns(active: 1, required: 0);
        await PassAtOffset(TimeSpan.FromMinutes(4));
        alerts.OpenCount("plugin.pool_degraded").Should().Be(0);

        PoolRuns(active: 1);
        await PassAtOffset(TimeSpan.FromMinutes(5));
        alerts.OpenCount("plugin.pool_degraded").Should().Be(0);

        await PassAtOffset(TimeSpan.FromMinutes(7) + TimeSpan.FromSeconds(1));
        alerts.OpenCount("plugin.pool_degraded").Should().Be(1);
    }

    [Fact]
    public async Task A_pool_that_needs_a_process_and_has_no_silo_reading_skips_the_pass_and_leaves_a_standing_degraded_alert_open()
    {
        alerts.SeedOpen("plugin.pool_degraded", new() { ["poolId"] = "garage" });
        poolFacts.Pools.Add(new ConnectingPoolFact("garage", 1, 3, null));
        reports.Set(Report(Own));

        var result = await Pass();

        result.Skipped.Should().BeTrue();
        alerts.OpenCount("plugin.pool_degraded").Should().Be(1);
    }

    [Fact]
    public async Task A_failed_read_of_the_pool_facts_skips_the_pass_and_leaves_a_standing_degraded_alert_open()
    {
        alerts.SeedOpen("plugin.pool_degraded", new() { ["poolId"] = "garage" });
        reports.Set(Report(Own));
        poolFacts.Unreadable = true;

        var result = await Pass();

        result.Skipped.Should().BeTrue();
        alerts.OpenCount("plugin.pool_degraded").Should().Be(1);
    }

    [Fact]
    public async Task A_replica_that_does_not_answer_does_not_hold_the_degraded_alert_open()
    {
        poolFacts.Pools.Add(ConnectingPool("garage", replicas: 3, active: 1));
        reports.Set(Report(Own));
        await PassAtOffset(TimeSpan.Zero);
        await PassAtOffset(TimeSpan.FromMinutes(3));
        reports.Silence("reeve-1");
        PoolRuns(active: 3);

        await PassAtOffset(TimeSpan.FromMinutes(4));

        alerts.OpenCount("plugin.pool_degraded").Should().Be(0);
    }

    private sealed class FakeAlertStore : IAlertRegistry
    {
        private readonly Dictionary<string, AlertRecord> rows = new(StringComparer.Ordinal);
        public DateTimeOffset Now { get; set; } = T0;
        public Guid? FailRaiseFor { get; set; }
        public bool FailNextClear { get; set; }
        public int RowCount => rows.Count;
        public int Raises { get; private set; }

        public AlertRecord? Find(string fingerprint) => rows.GetValueOrDefault(fingerprint);

        public int OpenCount(string kind) => rows.Values.Count(r => r.Kind == kind && r.State == AlertState.Open);

        public void SeedOpen(string kind, Dictionary<string, string> parameters) =>
            rows["seed-" + kind] = new AlertRecord(Guid.NewGuid(), "seed-" + kind, kind, parameters, null, IssueSeverity.Error,
                AlertLifecycle.Condition, new AlertPayload("seeded", null, null, null, null), true, AlertState.Open, 1, 1, T0, T0, null, 1, T0,
                null, null, null, null);

        public Task RaiseAsync(AlertRaiseRequest request, int countDelta = 1, CancellationToken cancellationToken = default)
        {
            if (FailRaiseFor is { } id && request.Fingerprint.PluginInstanceId == id) throw new InvalidOperationException("write failed");
            Raises++;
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

        public IEnumerable<OpenAlertRef> ListOpen() => rows.Values.Where(r => r.State == AlertState.Open)
            .Select(r => new OpenAlertRef(r.Fingerprint, r.Kind, r.Parameters, r.Payload.MetadataJson, r.Payload.Message)).ToList();

        public Task<bool> AcknowledgeAsync(string fingerprint, Guid userId, DateTimeOffset now, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> SnoozeAsync(string fingerprint, TimeSpan duration, Guid? userId, string? note, DateTimeOffset now, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> SilenceAsync(string fingerprint, Guid? userId, string? note, DateTimeOffset now, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> RemoveSuppressionAsync(string fingerprint, AlertSuppressionMode mode, DateTimeOffset now, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
