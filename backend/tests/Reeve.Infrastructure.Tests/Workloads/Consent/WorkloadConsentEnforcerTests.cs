using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Alerts;
using Reeve.Application.Workloads;
using Reeve.Domain.Alerts;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Entities;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Domain.Network;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Domain;
using Reeve.Workloads.Providers.Kubernetes;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Consent;

public sealed class WorkloadConsentEnforcerTests : IDisposable
{
    private const string ModuleId = "acme.zwave";
    private const string WorkloadId = "controller";
    private const string Fingerprint = "fp-judged";
    private static readonly DateTimeOffset At = new(2026, 9, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid SourceId = new("22222222-2222-2222-2222-222222222222");

    private readonly ReeveDbContext db = new(
        new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private readonly ScriptedRequirements requirements = new();
    private readonly RecordingLifecycle lifecycle = new();
    private readonly IWorkloadInstanceRepository rows = Substitute.For<IWorkloadInstanceRepository>();
    private readonly IWorkloadReconcileInputsProvider inputs = Substitute.For<IWorkloadReconcileInputsProvider>();
    private readonly IActiveWorkloadIntentProvider intents = Substitute.For<IActiveWorkloadIntentProvider>();
    private readonly IWorkloadProviderSwitchGate switchGate = Substitute.For<IWorkloadProviderSwitchGate>();

    public WorkloadConsentEnforcerTests()
    {
        rows.ListByPluginInstanceAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>([]));
        intents.GetActiveIntentIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((Guid?)null);
    }

    public void Dispose() => db.Dispose();

    private WorkloadConsentEnforcer Enforcer() => new(
        db, Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db), requirements, lifecycle, rows, inputs, intents,
        switchGate, new AttachmentPinBuilder(), diagnostics, openAlerts, logger);

    private readonly RecordingDiagnostics diagnostics = new();
    private readonly IOpenAlertReader openAlerts = Substitute.For<IOpenAlertReader>();

    private readonly RecordingLogger<WorkloadConsentEnforcer> logger = new();

    [Fact]
    public async Task A_plugin_instance_that_does_not_exist_is_not_declared_and_nothing_is_written()
    {
        var result = await Enforcer().MaterializeAsync(Guid.NewGuid(), NoValues, false, default);

        result.Should().Be(new WorkloadConsentMaterializeResult(WorkloadConsentMaterializeOutcome.NotDeclared, "No such plugin instance."));
        lifecycle.Installs.Should().BeEmpty();
    }

    [Fact]
    public async Task Materializing_waits_while_a_provider_switch_is_pending_and_writes_nothing()
    {
        var instanceId = SeedInstance();
        SeedGrant(Profile(Service()));
        requirements.Install = Found(Service());
        switchGate.ReadAsync(Arg.Any<CancellationToken>())
            .Returns(new WorkloadProviderSwitchPending("kubernetes", "docker", null, null, null));

        var result = await Enforcer().MaterializeAsync(instanceId, NoValues, false, default);

        result.Outcome.Should().Be(WorkloadConsentMaterializeOutcome.Held);
        lifecycle.Installs.Should().BeEmpty();
    }

    [Fact]
    public async Task Materializing_proceeds_once_no_provider_switch_is_pending()
    {
        var instanceId = SeedInstance();
        SeedGrant(Profile(Service()));
        requirements.Install = Found(Service());
        switchGate.ReadAsync(Arg.Any<CancellationToken>()).Returns((WorkloadProviderSwitchPending?)null);

        var result = await Enforcer().MaterializeAsync(instanceId, NoValues, false, default);

        result.Outcome.Should().Be(WorkloadConsentMaterializeOutcome.Materialized);
    }

    [Fact]
    public async Task Materializing_needs_the_parameters()
    {
        var act = () => Enforcer().MaterializeAsync(SeedInstance(), null!, false, default);

        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task Enforcing_needs_a_module(string moduleId)
    {
        var act = () => Enforcer().EnforceModuleAsync(moduleId, default);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task Every_uncovered_workload_is_named_in_the_refusal()
    {
        var instanceId = SeedInstance();
        SeedGrant(Profile(Service()) with
        {
            Workloads = new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal) { ["other"] = Service() },
        });
        requirements.Install = Found(new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal)
        {
            ["b"] = Service(),
            ["a"] = Service(),
        });

        var result = await Enforcer().MaterializeAsync(instanceId, NoValues, false, default);

        result.Message.Should().Be("'a': no consent is recorded; 'b': no consent is recorded");
    }

    [Theory]
    [InlineData(WorkloadRequirementsStatus.NotFound, WorkloadConsentMaterializeOutcome.NotDeclared)]
    [InlineData(WorkloadRequirementsStatus.Invalid, WorkloadConsentMaterializeOutcome.Refused)]
    [InlineData(WorkloadRequirementsStatus.HostRefused, WorkloadConsentMaterializeOutcome.Refused)]
    public async Task Requirements_that_cannot_be_read_write_nothing(
        WorkloadRequirementsStatus status, WorkloadConsentMaterializeOutcome expected)
    {
        var instanceId = SeedInstance();
        SeedGrant(Profile(Service()));
        requirements.Install = status switch
        {
            WorkloadRequirementsStatus.NotFound => WorkloadRequirementsResult.NotFound("nothing declared (test)"),
            WorkloadRequirementsStatus.Invalid => WorkloadRequirementsResult.Invalid("unresolvable (test)"),
            _ => WorkloadRequirementsResult.HostRefused("the host refused (test)"),
        };

        var result = await Enforcer().MaterializeAsync(instanceId, NoValues, false, default);

        result.Outcome.Should().Be(expected);
        result.Message.Should().Contain("(test)");
        lifecycle.Installs.Should().BeEmpty();
    }

    [Fact]
    public async Task With_no_recorded_consent_nothing_is_materialized()
    {
        var instanceId = SeedInstance();
        requirements.Install = Found(Service());

        var result = await Enforcer().MaterializeAsync(instanceId, NoValues, false, default);

        result.Outcome.Should().Be(WorkloadConsentMaterializeOutcome.NotAccepted);
        result.Message.Should().Contain("no consent is recorded");
        lifecycle.Installs.Should().BeEmpty();
    }

    [Fact]
    public async Task A_profile_that_does_not_cover_the_requirements_materializes_nothing_and_names_the_workload()
    {
        var instanceId = SeedInstance();
        SeedGrant(Profile(Service()));
        requirements.Install = Found(Service() with { Privileged = true });

        var result = await Enforcer().MaterializeAsync(instanceId, NoValues, false, default);

        result.Outcome.Should().Be(WorkloadConsentMaterializeOutcome.NotAccepted);
        result.Message.Should().Contain($"'{WorkloadId}'");
        lifecycle.Installs.Should().BeEmpty();
    }

    [Fact]
    public async Task A_profile_with_no_entry_for_a_declared_workload_materializes_nothing()
    {
        var instanceId = SeedInstance();
        SeedGrant(new ConsentedDeploymentProfile(new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal)
        {
            ["another"] = Service(),
        }));
        requirements.Install = Found(Service());

        var result = await Enforcer().MaterializeAsync(instanceId, NoValues, false, default);

        result.Outcome.Should().Be(WorkloadConsentMaterializeOutcome.NotAccepted);
        result.Message.Should().Contain($"'{WorkloadId}': no consent is recorded");
    }

    [Fact]
    public async Task Covered_requirements_are_handed_to_the_library_with_the_judged_fingerprint_and_the_recorded_source()
    {
        var instanceId = SeedInstance();
        SeedGrant(Profile(Service()), installedVersion: "1.4.0");
        requirements.Install = Found(Service());
        var values = new Dictionary<string, string?>(StringComparer.Ordinal) { ["logLevel"] = "debug" };

        var result = await Enforcer().MaterializeAsync(instanceId, values, suppressReconcileNudge: true, default);

        result.Outcome.Should().Be(WorkloadConsentMaterializeOutcome.Materialized);
        var install = lifecycle.Installs.Should().ContainSingle().Subject;
        install.GroupInstanceId.Should().Be(instanceId);
        install.GroupId.Should().Be(ModuleId);
        install.SourceKey.Should().Be(SourceId.ToString("D"));
        install.Version.Should().Be("1.4.0");
        install.RequirementsFingerprint.Should().Be(Fingerprint, "the library refuses any other: it proves what was judged");
        install.Parameters.Should().BeSameAs(values);
        install.SuppressReconcileNudge.Should().BeTrue();
        install.AttachmentPins.Should().BeEmpty();

        var query = requirements.InstallQueries.Should().ContainSingle().Subject;
        query.GroupId.Should().Be(ModuleId);
        query.SourceKey.Should().Be(install.SourceKey, "the requirements judged are the ones at the source installed");
        query.Version.Should().Be("1.4.0");
        query.Parameters.Should().BeSameAs(values);
    }

    [Fact]
    public async Task A_bundled_module_is_installed_at_no_version()
    {
        var instanceId = SeedInstance();
        SeedGrant(Profile(Service()), sourceId: PluginGrant.BundledRepositoryId, installedVersion: "1.0.0");
        requirements.Install = Found(Service());

        await Enforcer().MaterializeAsync(instanceId, NoValues, false, default);

        var install = lifecycle.Installs.Should().ContainSingle().Subject;
        install.SourceKey.Should().Be(PluginGrant.BundledRepositoryId.ToString("D"));
        install.Version.Should().BeNull("a bundled module publishes no versions");
    }

    [Fact]
    public async Task Consented_names_become_a_pin_only_for_a_workload_on_an_operator_network()
    {
        var instanceId = SeedInstance();
        var operatorNetwork = Service() with { NetworkMode = WorkloadNetworkMode.OperatorNetwork };
        SeedGrant(
            new ConsentedDeploymentProfile(new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal)
            {
                [WorkloadId] = operatorNetwork,
                ["sidecar"] = Service(),
            })
            {
                AttachmentNames = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
                {
                    [WorkloadId] = ["cam-vlan"],
                    ["sidecar"] = ["side-vlan"],
                },
            });
        requirements.Install = Found(new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal)
        {
            [WorkloadId] = operatorNetwork,
            ["sidecar"] = Service(),
        });

        await Enforcer().MaterializeAsync(instanceId, NoValues, false, default);

        var pins = lifecycle.Installs.Should().ContainSingle().Subject.AttachmentPins;
        pins.Should().ContainSingle().Which.Key.Should().Be(WorkloadId,
            "a pin on the cluster-network sidecar would park it as drifted");
        pins[WorkloadId].Should().BeEquivalentTo(new
        {
            AttachmentNames = new[] { "cam-vlan" },
        });
    }

    [Fact]
    public async Task Materialize_pins_the_consented_names_in_declared_order()
    {
        var instanceId = SeedInstance();
        var operatorNetwork = Service() with { NetworkMode = WorkloadNetworkMode.OperatorNetwork };
        SeedGrant(
            Profile(operatorNetwork) with
            {
                AttachmentNames = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
                {
                    [WorkloadId] = ["lan-b", "lan-a"],
                },
            });
        requirements.Install = Found(operatorNetwork);

        var result = await Enforcer().MaterializeAsync(instanceId, NoValues, false, default);

        result.Outcome.Should().Be(WorkloadConsentMaterializeOutcome.Materialized);
        var pin = lifecycle.Installs.Should().ContainSingle().Subject.AttachmentPins.Should().ContainKey(WorkloadId).WhoseValue;
        pin.Mode.Should().Be(WorkloadNetworkMode.OperatorNetwork);
        pin.AttachmentNames.Should().Equal(["lan-b", "lan-a"], "the consent names the attachments; what is behind them is not judged");
    }

    [Theory]
    [InlineData(WorkloadMaterializeOutcome.NotDeclared, WorkloadConsentMaterializeOutcome.NotDeclared)]
    [InlineData(WorkloadMaterializeOutcome.PreconditionFailed, WorkloadConsentMaterializeOutcome.Refused)]
    [InlineData(WorkloadMaterializeOutcome.VersionMismatch, WorkloadConsentMaterializeOutcome.Refused)]
    public async Task A_library_refusal_is_reported_with_its_message(
        WorkloadMaterializeOutcome library, WorkloadConsentMaterializeOutcome expected)
    {
        var instanceId = SeedInstance();
        SeedGrant(Profile(Service()));
        requirements.Install = Found(Service());
        lifecycle.Result = WorkloadMaterializeResult.Refused(library, "refused (test)");

        var result = await Enforcer().MaterializeAsync(instanceId, NoValues, false, default);

        result.Outcome.Should().Be(expected);
        result.Message.Should().Be("refused (test)");
    }

    [Fact]
    public async Task A_module_with_no_plugin_instance_is_left_alone()
    {
        SeedGrant(Profile(Service()));

        await Enforcer().EnforceModuleAsync(ModuleId, default);

        lifecycle.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task An_instance_with_an_update_in_flight_is_skipped()
    {
        var instanceId = SeedInstance();
        SeedRows(instanceId, Deployed(Privileged: true));
        intents.GetActiveIntentIdAsync(instanceId, Arg.Any<CancellationToken>()).Returns(Guid.NewGuid());

        await Enforcer().EnforceModuleAsync(ModuleId, default);

        lifecycle.Calls.Should().BeEmpty("the update owns its rows until it completes or rolls back");
    }

    [Fact]
    public async Task Consent_that_arrives_for_an_instance_with_no_rows_materializes_it()
    {
        var instanceId = SeedInstance();
        SeedGrant(Profile(Service()));
        requirements.Install = Found(Service());

        await Enforcer().EnforceModuleAsync(ModuleId, default);

        lifecycle.Installs.Should().ContainSingle().Which.GroupInstanceId.Should().Be(instanceId);
    }

    [Fact]
    public async Task An_instance_with_no_rows_and_no_consent_is_not_materialized()
    {
        SeedInstance();
        requirements.Install = Found(Service());

        await Enforcer().EnforceModuleAsync(ModuleId, default);

        lifecycle.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_deployed_privileged_workload_whose_consent_is_gone_is_torn_down_retaining_volumes()
    {
        var instanceId = SeedInstance();
        SeedRows(instanceId, Deployed(Privileged: true));

        await Enforcer().EnforceModuleAsync(ModuleId, default);

        lifecycle.Calls.Should().Equal($"uninstall {instanceId} RetainAll");
    }

    [Fact]
    public async Task A_deployed_workload_whose_only_privilege_is_an_fs_group_is_torn_down_retaining_volumes_when_consent_is_gone()
    {
        var instanceId = SeedInstance();
        SeedRows(instanceId, Deployed(Privileged: false, fsGroupOnly: true));

        await Enforcer().EnforceModuleAsync(ModuleId, default);

        lifecycle.Calls.Should().Equal($"uninstall {instanceId} RetainAll");
    }

    [Fact]
    public async Task A_frozen_row_turns_a_privileged_teardown_into_a_suspend()
    {
        var instanceId = SeedInstance();
        var frozen = Deployed(Privileged: true);
        frozen.TransitionTo(WorkloadInstanceState.Deploying, WorkloadStateReason.Provisioning, null, At);
        frozen.TransitionTo(WorkloadInstanceState.Healthy, WorkloadStateReason.HealthObserved, null, At);
        frozen.TransitionTo(WorkloadInstanceState.Switching, WorkloadStateReason.OperatorPaused, null, At);
        SeedRows(instanceId, frozen);

        await Enforcer().EnforceModuleAsync(ModuleId, default);

        lifecycle.Calls.Should().Equal($"suspend {instanceId}");
    }

    [Fact]
    public async Task A_frozen_row_beside_a_live_privileged_one_still_holds_the_teardown()
    {
        var instanceId = SeedInstance();
        var live = Deployed(Privileged: true);
        var frozen = Deployed(Privileged: false, workloadId: "sidecar");
        frozen.TransitionTo(WorkloadInstanceState.Deploying, WorkloadStateReason.Provisioning, null, At);
        frozen.TransitionTo(WorkloadInstanceState.Healthy, WorkloadStateReason.HealthObserved, null, At);
        frozen.TransitionTo(WorkloadInstanceState.Switching, WorkloadStateReason.OperatorPaused, null, At);
        SeedRows(instanceId, live, frozen);

        await Enforcer().EnforceModuleAsync(ModuleId, default);

        lifecycle.Calls.Should().Equal($"suspend {instanceId}");
    }

    [Fact]
    public async Task One_revoked_privileged_workload_tears_down_the_instance_beside_a_covered_one()
    {
        var instanceId = SeedInstance();
        SeedGrant(Profile(Service()));
        SeedRows(instanceId, Deployed(Privileged: false), Deployed(Privileged: true, workloadId: "bridge"));

        await Enforcer().EnforceModuleAsync(ModuleId, default);

        lifecycle.Calls.Should().Equal($"uninstall {instanceId} RetainAll");
    }

    [Fact]
    public async Task A_deployed_non_privileged_workload_whose_consent_is_gone_is_suspended()
    {
        var instanceId = SeedInstance();
        SeedRows(instanceId, Deployed(Privileged: false));

        await Enforcer().EnforceModuleAsync(ModuleId, default);

        lifecycle.Calls.Should().Equal($"suspend {instanceId}");
    }

    [Fact]
    public async Task A_lost_race_while_suspending_reloads_and_retries_until_the_revoke_lands()
    {
        var instanceId = SeedInstance();
        var row = Deployed(Privileged: false);
        SeedRows(instanceId, row);
        var failures = 0;
        lifecycle.OnSuspend = _ =>
        {
            if (failures++ == 0)
            {
                throw new WorkloadConcurrencyConflictException("lost race") { EntityId = row.Id };
            }
        };
        rows.ReloadAsync(row.Id, Arg.Any<CancellationToken>()).Returns(row);

        await Enforcer().EnforceModuleAsync(ModuleId, default);

        await rows.Received(1).ReloadAsync(row.Id, Arg.Any<CancellationToken>());
        lifecycle.Calls.Should().Equal($"suspend {instanceId}", $"suspend {instanceId}");
    }

    [Fact]
    public async Task A_workload_whose_requirements_grew_past_its_consent_is_suspended()
    {
        var instanceId = SeedInstance();
        SeedGrant(Profile(Service()));
        var row = SeedRows(instanceId, Deployed(Privileged: false));
        requirements.Edit[row.Id] = Found(Service() with { RunAsRoot = true });

        await Enforcer().EnforceModuleAsync(ModuleId, default);

        lifecycle.Calls.Should().Equal($"suspend {instanceId}");
    }

    [Fact]
    public async Task A_never_deployed_privileged_workload_without_consent_is_held_not_torn_down()
    {
        var instanceId = SeedInstance();
        var row = WorkloadInstance.Create(Guid.NewGuid(), instanceId, ModuleId, WorkloadId, At);
        SeedRows(instanceId, row, privileged: true);

        await Enforcer().EnforceModuleAsync(ModuleId, default);

        lifecycle.Calls.Should().Equal($"suspend {instanceId}");
    }

    [Fact]
    public async Task Covered_workloads_are_resumed()
    {
        var instanceId = SeedInstance();
        SeedGrant(Profile(Service()));
        SeedRows(instanceId, Deployed(Privileged: false));

        await Enforcer().EnforceModuleAsync(ModuleId, default);

        lifecycle.Calls.Should().Equal($"resume {instanceId}");
    }

    [Fact]
    public async Task A_disabled_instance_is_held_even_when_consent_covers_its_workloads()
    {
        var instanceId = SeedInstance(enabled: false);
        SeedGrant(Profile(Service()));
        SeedRows(instanceId, Deployed(Privileged: false));

        await Enforcer().EnforceModuleAsync(ModuleId, default);

        lifecycle.Calls.Should().Equal($"suspend {instanceId}");
    }

    [Fact]
    public async Task A_disabled_instance_whose_rows_cannot_be_judged_is_still_held()
    {
        var instanceId = SeedInstance(enabled: false);
        SeedRows(instanceId, Deployed(Privileged: false));
        requirements.Edit.Clear();

        await Enforcer().EnforceModuleAsync(ModuleId, default);

        lifecycle.Calls.Should().Equal($"suspend {instanceId}");
    }

    [Fact]
    public async Task Enabling_an_instance_whose_consent_is_still_withdrawn_keeps_it_held()
    {
        var instanceId = SeedInstance(enabled: true);
        var uncovered = Deployed(Privileged: false, workloadId: "sidecar");
        SeedGrant(Profile(Service()));
        SeedRows(instanceId, uncovered);
        requirements.Edit[uncovered.Id] = Found(Service(), workloadId: "sidecar");

        await Enforcer().EnforceInstanceAsync(instanceId, default);

        lifecycle.Calls.Should().Equal($"suspend {instanceId}");
    }

    [Fact]
    public async Task Enabling_an_instance_whose_consent_holds_resumes_it()
    {
        var instanceId = SeedInstance(enabled: true);
        SeedGrant(Profile(Service()));
        SeedRows(instanceId, Deployed(Privileged: false));

        await Enforcer().EnforceInstanceAsync(instanceId, default);

        lifecycle.Calls.Should().Equal($"resume {instanceId}");
    }

    [Fact]
    public async Task Enforcing_one_instance_leaves_the_other_instances_of_the_module_alone()
    {
        var enabled = SeedInstance(enabled: true);
        var disabled = SeedInstance(enabled: false);
        SeedGrant(Profile(Service()));
        SeedRows(disabled, Deployed(Privileged: false));

        await Enforcer().EnforceInstanceAsync(disabled, default);

        lifecycle.Calls.Should().Equal($"suspend {disabled}");
        lifecycle.Calls.Should().NotContain(call => call.Contains(enabled.ToString()));
    }

    [Fact]
    public async Task A_missing_instance_or_one_with_an_update_in_flight_is_not_enforced()
    {
        var updating = SeedInstance(enabled: false);
        intents.GetActiveIntentIdAsync(updating, Arg.Any<CancellationToken>()).Returns((Guid?)Guid.NewGuid());

        await Enforcer().EnforceInstanceAsync(updating, default);
        await Enforcer().EnforceInstanceAsync(Guid.NewGuid(), default);

        lifecycle.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_disabled_instance_is_materialized_without_a_nudge_and_held()
    {
        var instanceId = SeedInstance(enabled: false);
        SeedGrant(Profile(Service()));
        requirements.Install = Found(Service());

        await Enforcer().EnforceModuleAsync(ModuleId, default);

        lifecycle.Installs.Should().ContainSingle().Which.SuppressReconcileNudge.Should().BeTrue();
        lifecycle.Calls.Should().Equal($"materialize {instanceId}", $"suspend {instanceId}");
    }

    [Fact]
    public async Task Disabling_an_instance_whose_workloads_the_operator_paused_is_still_suspended_by_the_host()
    {
        var instanceId = SeedInstance(enabled: false);
        SeedGrant(Profile(Service()));
        SeedRows(instanceId, OperatorPaused(Deployed(Privileged: false)));

        await Enforcer().EnforceInstanceAsync(instanceId, default);

        lifecycle.Calls.Should().Equal($"suspend {instanceId}");
    }

    [Fact]
    public async Task Enabling_an_instance_whose_workloads_the_operator_paused_releases_them()
    {
        var instanceId = SeedInstance(enabled: true);
        SeedGrant(Profile(Service()));
        SeedRows(instanceId, OperatorPaused(Deployed(Privileged: false)));

        await Enforcer().EnforceInstanceAsync(instanceId, default);

        lifecycle.Calls.Should().Equal($"resume {instanceId}");
    }

    [Fact]
    public async Task A_lost_race_while_holding_a_freshly_materialized_disabled_instance_retries_the_hold()
    {
        var instanceId = SeedInstance(enabled: false);
        SeedGrant(Profile(Service()));
        requirements.Install = Found(Service());
        var row = SeedRows(instanceId, Deployed(Privileged: false));
        var failures = 0;
        lifecycle.OnSuspend = _ =>
        {
            if (failures++ == 0)
            {
                throw new WorkloadConcurrencyConflictException("lost race") { EntityId = row.Id };
            }
        };
        rows.ReloadAsync(row.Id, Arg.Any<CancellationToken>()).Returns(row);

        await Enforcer().MaterializeAsync(instanceId, NoValues, suppressReconcileNudge: false, default);

        lifecycle.Calls.Should().Equal($"materialize {instanceId}", $"suspend {instanceId}", $"suspend {instanceId}");
    }

    [Fact]
    public async Task An_enabled_instance_whose_rows_cannot_be_judged_resumes_nothing()
    {
        var instanceId = SeedInstance(enabled: true);
        SeedRows(instanceId, Deployed(Privileged: false));
        requirements.Edit.Clear();

        await Enforcer().EnforceInstanceAsync(instanceId, default);

        lifecycle.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task Materializing_for_a_disabled_instance_writes_the_rows_without_a_nudge_and_holds_them_whoever_asks()
    {
        var instanceId = SeedInstance(enabled: false);
        SeedGrant(Profile(Service()));
        requirements.Install = Found(Service());

        var result = await Enforcer().MaterializeAsync(instanceId, NoValues, suppressReconcileNudge: false, default);

        result.Outcome.Should().Be(WorkloadConsentMaterializeOutcome.Materialized);
        lifecycle.Installs.Should().ContainSingle().Which.SuppressReconcileNudge.Should().BeTrue();
        lifecycle.Calls.Should().Equal($"materialize {instanceId}", $"suspend {instanceId}");
    }

    [Fact]
    public async Task Materializing_for_an_enabled_instance_nudges_and_holds_nothing()
    {
        var instanceId = SeedInstance(enabled: true);
        SeedGrant(Profile(Service()));
        requirements.Install = Found(Service());

        await Enforcer().MaterializeAsync(instanceId, NoValues, suppressReconcileNudge: false, default);

        lifecycle.Installs.Should().ContainSingle().Which.SuppressReconcileNudge.Should().BeFalse();
        lifecycle.Calls.Should().Equal($"materialize {instanceId}");
    }

    [Fact]
    public async Task A_materialize_the_consent_refused_holds_nothing_for_a_disabled_instance()
    {
        var instanceId = SeedInstance(enabled: false);
        requirements.Install = Found(Service());

        await Enforcer().MaterializeAsync(instanceId, NoValues, suppressReconcileNudge: false, default);

        lifecycle.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task One_uncovered_workload_suspends_the_whole_instance()
    {
        var instanceId = SeedInstance();
        SeedGrant(Profile(Service()));
        var covered = Deployed(Privileged: false);
        var uncovered = Deployed(Privileged: false, workloadId: "sidecar");
        SeedRows(instanceId, covered, uncovered);
        requirements.Edit[uncovered.Id] = Found(Service(), workloadId: "sidecar");

        await Enforcer().EnforceModuleAsync(ModuleId, default);

        lifecycle.Calls.Should().Equal($"suspend {instanceId}");
    }

    [Fact]
    public async Task Rows_that_cannot_be_judged_and_terminating_rows_change_nothing()
    {
        var instanceId = SeedInstance();
        var unresolved = Deployed(Privileged: true);
        var undeclared = Deployed(Privileged: true, workloadId: "gone");
        var terminating = Deployed(Privileged: true, workloadId: "leaving");
        terminating.TransitionTo(WorkloadInstanceState.Terminating, WorkloadStateReason.Uninstalling, null, At);
        SeedRows(instanceId, unresolved, undeclared, terminating);
        requirements.Edit[unresolved.Id] = WorkloadRequirementsResult.Invalid("unresolvable (test)");
        inputs.GetInputsAsync(undeclared, Arg.Any<CancellationToken>()).Returns(WorkloadReconcileInputsResult.NotDeclared);

        await Enforcer().EnforceModuleAsync(ModuleId, default);

        lifecycle.Calls.Should().BeEmpty("the reconciler applies none of them either");
    }

    [Fact]
    public async Task A_workload_the_host_refuses_is_not_judged_so_a_revoked_consent_does_not_tear_it_down()
    {
        var instanceId = SeedInstance();
        var row = SeedRows(instanceId, Deployed(Privileged: true));
        inputs.GetInputsAsync(row, Arg.Any<CancellationToken>())
            .Returns(WorkloadReconcileInputsResult.HostRefused("the host refused (test)"));

        await Enforcer().EnforceModuleAsync(ModuleId, default);

        lifecycle.Calls.Should().BeEmpty("suspending on a host condition would revoke a live token");
        logger.Warnings.Should().ContainSingle().Which.Should()
            .Contain("the host refused (test)").And.Contain(row.Id.ToString());
    }

    [Fact]
    public async Task Requirements_the_host_refuses_are_not_judged_and_the_reason_is_logged()
    {
        var instanceId = SeedInstance();
        var row = SeedRows(instanceId, Deployed(Privileged: true));
        requirements.Edit[row.Id] = WorkloadRequirementsResult.HostRefused("the host refused (test)");

        await Enforcer().EnforceModuleAsync(ModuleId, default);

        lifecycle.Calls.Should().BeEmpty();
        logger.Warnings.Should().ContainSingle().Which.Should()
            .Contain("the host refused (test)").And.Contain(row.Id.ToString());
    }

    [Fact]
    public async Task A_refused_row_does_not_stop_the_rows_after_it_from_being_judged()
    {
        var instanceId = SeedInstance();
        SeedGrant(Profile(Service()));
        var refused = Deployed(Privileged: false, workloadId: "bridge");
        var covered = Deployed(Privileged: false);
        var uncovered = Deployed(Privileged: false, workloadId: "sidecar");
        SeedRows(instanceId, refused, covered, uncovered);
        inputs.GetInputsAsync(refused, Arg.Any<CancellationToken>())
            .Returns(WorkloadReconcileInputsResult.HostRefused("the host refused (test)"));
        requirements.Edit[uncovered.Id] = Found(Service(), workloadId: "sidecar");

        await Enforcer().EnforceModuleAsync(ModuleId, default);

        lifecycle.Calls.Should().Equal($"suspend {instanceId}");
    }

    [Fact]
    public async Task An_undeclared_row_is_skipped_quietly()
    {
        var instanceId = SeedInstance();
        var row = SeedRows(instanceId, Deployed(Privileged: true));
        inputs.GetInputsAsync(row, Arg.Any<CancellationToken>()).Returns(WorkloadReconcileInputsResult.NotDeclared);

        await Enforcer().EnforceModuleAsync(ModuleId, default);

        lifecycle.Calls.Should().BeEmpty();
        logger.Warnings.Should().BeEmpty("a workload that is gone is nothing wrong");
    }

    [Fact]
    public async Task Module_ids_match_the_plugin_instances_without_regard_to_case()
    {
        var instanceId = SeedInstance(moduleId: "ACME.Zwave ");
        SeedRows(instanceId, Deployed(Privileged: false));

        await Enforcer().EnforceModuleAsync(ModuleId, default);

        lifecycle.Calls.Should().Equal($"suspend {instanceId}");
    }

    [Fact]
    public async Task Enforcing_everything_visits_modules_in_ordinal_order()
    {
        var later = SeedInstance(moduleId: "acme.b");
        var earlier = SeedInstance(moduleId: "acme.a");
        SeedRows(later, Deployed(Privileged: false, moduleId: "acme.b"));
        SeedRows(earlier, Deployed(Privileged: false, moduleId: "acme.a"));

        await Enforcer().EnforceAllAsync(default);

        lifecycle.Calls.Should().Equal($"suspend {earlier}", $"suspend {later}");
    }

    [Fact]
    public async Task A_module_whose_enforcement_throws_is_held_and_the_other_modules_are_still_enforced()
    {
        var first = SeedInstance(moduleId: "acme.first");
        var sibling = SeedInstance(moduleId: "ACME.first");
        var second = SeedInstance(moduleId: "acme.second");
        var failing = SeedRows(first, Deployed(Privileged: false, moduleId: "acme.first"));
        inputs.GetInputsAsync(failing, Arg.Any<CancellationToken>())
            .Returns<WorkloadReconcileInputsResult>(_ => throw new InvalidOperationException("db down (test)"));
        SeedRows(second, Deployed(Privileged: false, moduleId: "acme.second"));

        await Enforcer().EnforceAllAsync(default);

        lifecycle.Calls.Should().BeEquivalentTo($"suspend {first}", $"suspend {sibling}", $"suspend {second}");
        logger.Entries.Where(entry => entry.Level == LogLevel.Error).Should().ContainSingle();
        diagnostics.Raised.Should().BeEquivalentTo([first, sibling], "the operator sees that the check could not run and is retried");
    }

    [Fact]
    public async Task A_module_held_after_a_failed_enforcement_leaves_an_instance_an_update_owns_alone()
    {
        var owned = SeedInstance(moduleId: "acme.first");
        var free = SeedInstance(moduleId: "acme.first");
        rows.ListByPluginInstanceAsync(free, Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<WorkloadInstance>>(_ => throw new InvalidOperationException("db down (test)"), _ => []);
        intents.GetActiveIntentIdAsync(owned, Arg.Any<CancellationToken>()).Returns(Guid.NewGuid());

        await Enforcer().EnforceAllAsync(default);

        lifecycle.Calls.Should().Equal($"suspend {free}");
    }

    [Fact]
    public async Task A_held_instance_whose_consent_check_now_succeeds_is_judged_again_and_its_alert_cleared()
    {
        var instanceId = SeedInstance();
        SeedGrant(Profile(Service()));
        SeedRows(instanceId, Deployed(Privileged: false));
        HeldAlertsFor(instanceId);

        await Enforcer().RetryHeldAsync(default);

        lifecycle.Calls.Should().Equal($"resume {instanceId}");
        diagnostics.Cleared.Should().Equal(instanceId);
    }

    [Fact]
    public async Task A_held_instance_whose_consent_check_fails_again_stays_held_with_its_alert()
    {
        var instanceId = SeedInstance();
        var row = SeedRows(instanceId, Deployed(Privileged: false));
        inputs.GetInputsAsync(row, Arg.Any<CancellationToken>())
            .Returns<WorkloadReconcileInputsResult>(_ => throw new InvalidOperationException("db down (test)"));
        HeldAlertsFor(instanceId);

        await Enforcer().RetryHeldAsync(default);

        lifecycle.Calls.Should().BeEmpty();
        diagnostics.Cleared.Should().BeEmpty();
    }

    [Fact]
    public async Task A_held_instance_with_a_workload_the_check_could_not_judge_keeps_its_alert()
    {
        var instanceId = SeedInstance();
        SeedGrant(Profile(Service()));
        var row = SeedRows(instanceId, Deployed(Privileged: false));
        inputs.GetInputsAsync(row, Arg.Any<CancellationToken>())
            .Returns(WorkloadReconcileInputsResult.HostRefused("the host refused (test)"));
        HeldAlertsFor(instanceId);

        await Enforcer().RetryHeldAsync(default);

        diagnostics.Cleared.Should().BeEmpty();
    }

    [Fact]
    public async Task A_held_alert_of_a_plugin_instance_that_is_gone_is_cleared()
    {
        var gone = Guid.NewGuid();
        HeldAlertsFor(gone);

        await Enforcer().RetryHeldAsync(default);

        diagnostics.Cleared.Should().Equal(gone);
    }

    private void HeldAlertsFor(params Guid[] instanceIds) =>
        openAlerts.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(instanceIds.Select(id => new OpenAlertRef(
                    PluginIssueAlerts.FingerprintOf(id, PluginIssueAlerts.WorkloadConsentUncheckedCode).Hash,
                    "workload.diagnostic",
                    new Dictionary<string, string> { ["pluginInstanceId"] = id.ToString("D"), ["code"] = PluginIssueAlerts.WorkloadConsentUncheckedCode },
                    null))
                .Append(new OpenAlertRef("other", "workload.diagnostic",
                    new Dictionary<string, string> { ["pluginInstanceId"] = Guid.NewGuid().ToString("D"), ["code"] = "workload.controller.unavailable" }, null))
                .ToList());

    [Fact]
    public async Task A_module_that_can_be_neither_enforced_nor_held_fails_the_pass_after_the_other_modules_are_enforced()
    {
        var first = SeedInstance(moduleId: "acme.first");
        var second = SeedInstance(moduleId: "acme.second");
        rows.ListByPluginInstanceAsync(first, Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<WorkloadInstance>>(_ => throw new InvalidOperationException("db down (test)"));
        SeedRows(second, Deployed(Privileged: false, moduleId: "acme.second"));

        var act = () => Enforcer().EnforceAllAsync(default);

        (await act.Should().ThrowAsync<WorkloadConsentHoldFailedException>()).Which.ModuleIds.Should().Equal("acme.first");
        lifecycle.Calls.Should().Equal($"suspend {second}");
    }

    [Fact]
    public void Only_operator_network_workloads_with_consented_names_are_named_for_a_pin()
    {
        var operatorNetwork = Service() with { NetworkMode = WorkloadNetworkMode.OperatorNetwork };
        var required = new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal)
        {
            ["named"] = operatorNetwork,
            ["unnamed"] = operatorNetwork,
            ["empty"] = operatorNetwork,
            ["cluster"] = Service(),
        };
        var profile = new ConsentedDeploymentProfile(required)
        {
            AttachmentNames = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
            {
                ["named"] = ["net-b", "net-a"],
                ["empty"] = [],
                ["cluster"] = ["net-c"],
            },
        };

        var names = WorkloadConsentEnforcer.ConsentedOperatorNetworkNames(required, profile);

        names.Should().ContainSingle().Which.Key.Should().Be("named");
        names["named"].Should().Equal("net-b", "net-a");
    }

    [Fact]
    public void Uncovered_lists_each_workload_in_order_and_nothing_when_all_are_covered()
    {
        var required = new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal)
        {
            ["b"] = Service() with { Privileged = true, RunAsRoot = true },
            ["a"] = Service(),
            ["c"] = Service(),
        };
        var profile = new ConsentedDeploymentProfile(new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal)
        {
            ["b"] = Service(),
            ["c"] = Service(),
        });

        var reasons = WorkloadConsentEnforcer.Uncovered(required, profile);

        reasons.Should().HaveCount(2);
        reasons[0].Should().Be("'a': no consent is recorded");
        reasons[1].Should().StartWith("'b': ").And.NotContain("no consent is recorded").And.Contain(", ");
        WorkloadConsentEnforcer.Uncovered(required, profile with { Workloads = required }).Should().BeEmpty();
        WorkloadConsentEnforcer.Uncovered(required, null).Should().Equal("no consent is recorded");
    }

    private static readonly IReadOnlyDictionary<string, string?> NoValues = new Dictionary<string, string?>(StringComparer.Ordinal);

    private static WorkloadPrivilegeRequirements Service() => new() { Kind = WorkloadKind.Service };

    private static ConsentedDeploymentProfile Profile(WorkloadPrivilegeRequirements requirements)
        => new(new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal) { [WorkloadId] = requirements });

    private static WorkloadRequirementsResult Found(WorkloadPrivilegeRequirements requirements, string workloadId = WorkloadId)
        => Found(new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal) { [workloadId] = requirements });

    private static WorkloadRequirementsResult Found(IReadOnlyDictionary<string, WorkloadPrivilegeRequirements> after)
        => WorkloadRequirementsResult.Found(new WorkloadRequirementsRead
        {
            After = after,
            Changes = new Dictionary<string, WorkloadPrivilegeRequirementsDiff>(),
            AddedWorkloadIds = [.. after.Keys],
            RemovedWorkloadIds = [],
            Fingerprint = Fingerprint,
        });

    private Guid SeedInstance(string moduleId = ModuleId, bool enabled = true)
    {
        var id = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(id, moduleId, "Instance", enabled, At));
        db.SaveChanges();
        return id;
    }

    private void SeedGrant(
        ConsentedDeploymentProfile profile,
        Guid? sourceId = null,
        string installedVersion = "1.0.0")
    {
        var grant = new PluginGrant(
            sourceId ?? SourceId, ModuleId, [PluginPermissions.WorkloadsDeploy], [], [], At, installedVersion: installedVersion);
        grant.SetConsentedProfile(profile, At);

        db.PluginGrants.Add(grant);
        db.SaveChanges();
        db.ChangeTracker.Clear();
    }

    private WorkloadInstance Deployed(bool Privileged, string workloadId = WorkloadId, string moduleId = ModuleId, bool fsGroupOnly = false)
    {
        var row = WorkloadInstance.Create(Guid.NewGuid(), Guid.NewGuid(), moduleId, workloadId, At);
        row.SetProvider(KubernetesProvider.Id, At);
        if (Privileged)
        {
            privilegedRows.Add(row.Id);
        }

        if (fsGroupOnly)
        {
            fsGroupRows.Add(row.Id);
        }

        return row;
    }

    private static WorkloadInstance OperatorPaused(WorkloadInstance row)
    {
        row.TransitionTo(WorkloadInstanceState.Suspended, WorkloadStateReason.OperatorPaused, "Paused by operator.", At);
        return row;
    }

    private WorkloadInstance SeedRows(Guid instanceId, params WorkloadInstance[] seeded)
        => SeedRows(instanceId, seeded, privileged: null);

    private WorkloadInstance SeedRows(Guid instanceId, WorkloadInstance row, bool privileged)
        => SeedRows(instanceId, [row], privileged);

    private WorkloadInstance SeedRows(Guid instanceId, WorkloadInstance[] seeded, bool? privileged)
    {
        rows.ListByPluginInstanceAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>(seeded));
        foreach (var row in seeded)
        {
            var isPrivileged = privileged ?? privilegedRows.Contains(row.Id);
            var declared = fsGroupRows.Contains(row.Id) ? new WorkloadPrivileges { FsGroup = 4242 }
                : isPrivileged ? new WorkloadPrivileges { Privileged = true } : null;
            inputs.GetInputsAsync(row, Arg.Any<CancellationToken>()).Returns(InputsFor(row.WorkloadId, declared));
            requirements.Edit.TryAdd(row.Id, Found(Service(), row.WorkloadId));
        }

        return seeded[0];
    }

    private readonly HashSet<Guid> privilegedRows = [];
    private readonly HashSet<Guid> fsGroupRows = [];

    private static WorkloadReconcileInputsResult InputsFor(string workloadId, WorkloadPrivileges? privileges) => WorkloadReconcileInputsResult.Declared(new()
    {
        WorkloadManifest = new WorkloadManifest
        {
            Id = workloadId,
            DisplayName = workloadId,
            Image = new WorkloadImage { Ref = "reg/img", Digest = "sha256:" + new string('a', 64) },
            Kind = WorkloadKind.Service,
            Health = new WorkloadHealth { Mode = WorkloadHealthMode.Container },
            Privileges = privileges,
        },
        ResolvedParameters = new Dictionary<string, string?>(),
        Settings = new WorkloadOrchestratorSettings(),
        Bootstrap = new WorkloadBootstrapContext { InstanceId = Guid.NewGuid(), SecretName = "reeve-wl-secret" },
        EffectiveProvider = KubernetesProvider.Descriptor,
        Namer = DefaultWorkloadResourceNamer.Instance,
    });

    private sealed class ScriptedRequirements : IWorkloadRequirementsService
    {
        public WorkloadRequirementsResult Install { get; set; } = WorkloadRequirementsResult.NotFound("unscripted (test)");

        public Dictionary<Guid, WorkloadRequirementsResult> Edit { get; } = [];

        public List<WorkloadInstallRequirementsQuery> InstallQueries { get; } = [];

        public Task<WorkloadRequirementsResult> ForInstallAsync(
            WorkloadInstallRequirementsQuery query, CancellationToken cancellationToken = default)
        {
            InstallQueries.Add(query);
            return Task.FromResult(Install);
        }

        public Task<WorkloadRequirementsResult> ForParameterEditAsync(
            Guid workloadInstanceId, IReadOnlyDictionary<string, string?> newValues, CancellationToken cancellationToken = default)
            => Task.FromResult(Edit.TryGetValue(workloadInstanceId, out var read)
                ? read
                : WorkloadRequirementsResult.NotFound("unscripted (test)"));

        public Task<WorkloadRequirementsResult> ForUpdateAsync(
            Guid moduleInstanceId,
            string targetVersion,
            IReadOnlyDictionary<string, string?>? operatorParameters = null,
            IReadOnlyCollection<string>? adoptDeclaredResourceWorkloadIds = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class RecordingDiagnostics : IWorkloadDiagnosticsSinkFactory
    {
        public List<Guid> Raised { get; } = [];

        public List<Guid> Cleared { get; } = [];

        public IWorkloadDiagnosticsSink Create(Guid instanceId) => new Sink(this, instanceId);

        public void Prune(IEnumerable<Guid> liveInstanceIds)
        {
        }

        private sealed class Sink(RecordingDiagnostics owner, Guid instanceId) : IWorkloadDiagnosticsSink
        {
            public Task RaiseAsync(WorkloadDiagnostic diagnostic, CancellationToken cancellationToken = default)
            {
                if (diagnostic.Code == PluginIssueAlerts.WorkloadConsentUncheckedCode) owner.Raised.Add(instanceId);
                return Task.CompletedTask;
            }

            public Task ClearAsync(string code, CancellationToken cancellationToken = default)
            {
                if (code == PluginIssueAlerts.WorkloadConsentUncheckedCode && !owner.Cleared.Contains(instanceId)) owner.Cleared.Add(instanceId);
                return Task.CompletedTask;
            }
        }
    }

    private sealed class RecordingLifecycle : IWorkloadLifecycleService
    {
        public Task<WorkloadForgetResult> ForgetAsync(
            Guid workloadInstanceId, Guid? actingUserId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public WorkloadMaterializeResult Result { get; set; } = WorkloadMaterializeResult.Materialized;

        public List<WorkloadGroupInstall> Installs { get; } = [];

        public List<string> Calls { get; } = [];

        public Action<Guid>? OnSuspend { get; set; }

        public Task<WorkloadMaterializeResult> MaterializeAsync(WorkloadGroupInstall install, CancellationToken cancellationToken = default)
        {
            Installs.Add(install);
            Calls.Add($"materialize {install.GroupInstanceId}");
            return Task.FromResult(Result);
        }

        public Task SuspendAsync(Guid moduleInstanceId, CancellationToken cancellationToken = default)
        {
            Calls.Add($"suspend {moduleInstanceId}");
            OnSuspend?.Invoke(moduleInstanceId);
            return Task.CompletedTask;
        }

        public Task ResumeAsync(Guid moduleInstanceId, CancellationToken cancellationToken = default)
        {
            Calls.Add($"resume {moduleInstanceId}");
            return Task.CompletedTask;
        }

        public Task BeginUninstallAsync(Guid pluginInstanceId, WorkloadRetention retention, CancellationToken cancellationToken = default)
        {
            Calls.Add($"uninstall {pluginInstanceId} {retention}");
            return Task.CompletedTask;
        }

        public Task<WorkloadGroupAdoptOutcome> AdoptGroupAsync(
            string moduleId, string sourceKey, string? installedVersion, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task SetParametersAsync(
            Guid workloadInstanceId, IReadOnlyDictionary<string, string?> resolvedParameters, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> PinAttachmentAsync(Guid workloadInstanceId, WorkloadAttachmentPin? pin, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> CompleteTeardownAsync(WorkloadInstance instance, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
