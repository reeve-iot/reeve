using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Entities;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Secrets;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Infrastructure.Tests.Workloads;
using Reeve.Infrastructure.Workloads;
using Reeve.Workloads.Core;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Domain.Network;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Testing;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceDeploymentParamsTests
{
    private static readonly Reeve.Workloads.Core.WorkloadParameterSecretCodec ParameterCodec = new(
        Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("deployment-parameter-tests"));

    private static async Task<IReadOnlyDictionary<string, WorkloadSecretBindingPolicy.EffectiveParameters>> CandidateMapAsync(
        IWorkloadInstanceRepository repository, Guid pluginInstanceId, DeploymentManifest deployment,
        IReadOnlyDictionary<string, string?> submitted)
    {
        var rows = await repository.ListByPluginInstanceAsync(pluginInstanceId, CancellationToken.None);
        var prior = rows.ToDictionary(row => row.WorkloadId,
            row => (IReadOnlyDictionary<string, string?>)row.GetResolvedParameters(), StringComparer.Ordinal);
        return WorkloadSecretBindingPolicy.BuildCandidates(deployment.Workloads, prior, submitted,
            ParameterCodec, WorkloadDeploymentParameters.AmbiguousExistingClaimKeys(deployment));
    }

    [Fact]
    public void Prior_parameter_merge_is_scoped_by_workload_and_conflicts_do_not_become_keeps()
    {
        var merged = WorkloadDeploymentParameters.PriorParametersByWorkload([
            ("first", (IReadOnlyDictionary<string, string?>)new Dictionary<string, string?> { ["API_KEY"] = "first-value" }),
            ("second", new Dictionary<string, string?> { ["API_KEY"] = "second-value" }),
            ("same-workload", new Dictionary<string, string?> { ["OTHER"] = "one" }),
            ("same-workload", new Dictionary<string, string?> { ["OTHER"] = "two" }),
        ]);

        merged["first"]["API_KEY"].Should().Be("first-value");
        merged["second"]["API_KEY"].Should().Be("second-value");
        merged["same-workload"]["OTHER"].Should().BeNull("an ambiguous prior must not authorize a submitted literal as a keep");
    }

    [Fact]
    public void Filter_keeps_only_the_parameters_the_workload_declares()
    {
        var workload = WorkloadWith("zwave-js", parameters: new[] { Param("devicePath"), Param("nodeSelector") });
        var all = new Dictionary<string, string?>
        {
            ["devicePath"] = "/dev/ttyUSB0",
            ["nodeSelector"] = "kubernetes.io/hostname=node-a",
            ["someOtherWorkloadParam"] = "nope",
        };

        var filtered = WorkloadDeploymentParameters.FilterDeploymentParametersForWorkload(workload, all);

        filtered.Should().ContainKey("devicePath").WhoseValue.Should().Be("/dev/ttyUSB0");
        filtered.Should().ContainKey("nodeSelector").WhoseValue.Should().Be("kubernetes.io/hostname=node-a");
        filtered.Should().NotContainKey("someOtherWorkloadParam",
            "a parameter this workload does not declare is dropped so the save-time resolver never rejects the batch");
    }

    [Fact]
    public void Filter_routes_existingClaim_only_to_the_workload_declaring_that_volume()
    {
        var storeful = WorkloadWith("zwave-js", volumes: new[] { Volume("state") });
        var stateless = WorkloadWith("zwave-ui");
        var all = new Dictionary<string, string?>
        {
            ["existingClaim.state"] = "reeve-wl-zwave-zwave-js-state-abc12345",
        };

        var forStoreful = WorkloadDeploymentParameters.FilterDeploymentParametersForWorkload(storeful, all);
        var forStateless = WorkloadDeploymentParameters.FilterDeploymentParametersForWorkload(stateless, all);

        forStoreful.Should().ContainKey("existingClaim.state",
            "the reserved restore-binding key is routed to the workload that declares that volume");
        forStateless.Should().NotContainKey("existingClaim.state",
            "a workload that does NOT declare the volume must not receive its existingClaim key");
    }

    [Fact]
    public void Filter_drops_an_existingClaim_for_a_volume_the_workload_does_not_declare()
    {
        var workload = WorkloadWith("zwave-js", volumes: new[] { Volume("state") });
        var all = new Dictionary<string, string?>
        {
            ["existingClaim.state"] = "reeve-wl-x",
            ["existingClaim.cache"] = "reeve-wl-y",
        };

        var filtered = WorkloadDeploymentParameters.FilterDeploymentParametersForWorkload(workload, all);

        filtered.Should().ContainKey("existingClaim.state");
        filtered.Should().NotContainKey("existingClaim.cache",
            "existingClaim for an undeclared volume is dropped (it would be rejected at save time)");
    }

    [Fact]
    public void Filter_keeps_indexed_device_keys_within_the_declared_slot_maxCount()
    {
        var workload = WorkloadWith("multi-cam", privileges: PrivilegesWithDeviceSlot("acc", maxCount: 4));
        var all = new Dictionary<string, string?>
        {
            ["acc[0]"] = "/dev/video0",
            ["acc[1]"] = "/dev/video1",
        };

        var filtered = WorkloadDeploymentParameters.FilterDeploymentParametersForWorkload(workload, all);

        filtered.Should().ContainKey("acc[0]").WhoseValue.Should().Be("/dev/video0");
        filtered.Should().ContainKey("acc[1]").WhoseValue.Should().Be("/dev/video1");
    }

    [Fact]
    public void Filter_drops_an_indexed_device_key_beyond_the_slot_maxCount()
    {
        var workload = WorkloadWith("multi-cam", privileges: PrivilegesWithDeviceSlot("acc", maxCount: 4));
        var all = new Dictionary<string, string?> { ["acc[9]"] = "/dev/video9" };

        var filtered = WorkloadDeploymentParameters.FilterDeploymentParametersForWorkload(workload, all);

        filtered.Should().NotContainKey("acc[9]",
            "index 9 is outside the declared maxCount of 4, so it is unknown exactly like any undeclared name");
    }

    [Fact]
    public void Filter_still_keeps_a_declared_name_and_existingClaim_alongside_indexed_device_keys()
    {
        var workload = WorkloadWith(
            "multi-cam",
            parameters: new[] { Param("nodeSelector") },
            volumes: new[] { Volume("state") },
            privileges: PrivilegesWithDeviceSlot("acc", maxCount: 4));
        var all = new Dictionary<string, string?>
        {
            ["nodeSelector"] = "kubernetes.io/hostname=node-a",
            ["existingClaim.state"] = "reeve-wl-multi-cam-state-abc12345",
            ["acc[0]"] = "/dev/video0",
        };

        var filtered = WorkloadDeploymentParameters.FilterDeploymentParametersForWorkload(workload, all);

        filtered.Should().ContainKey("nodeSelector");
        filtered.Should().ContainKey("existingClaim.state");
        filtered.Should().ContainKey("acc[0]");
    }

    [Fact]
    public void AmbiguousExistingClaimKeys_flags_a_volume_id_shared_by_two_workloads()
    {
        var a = WorkloadWith("zwave-js", volumes: new[] { Volume("state") });
        var b = WorkloadWith("zwave-ui", volumes: new[] { Volume("state") });
        var c = WorkloadWith("zwave-log", volumes: new[] { Volume("logs") });
        var deployment = DeploymentWith(a, b, c);

        var ambiguous = WorkloadDeploymentParameters.AmbiguousExistingClaimKeys(deployment);

        ambiguous.Should().Contain("existingClaim.state", "a volume id declared by >1 workload is ambiguous");
        ambiguous.Should().NotContain("existingClaim.logs", "a volume id unique to one workload is never ambiguous");
    }

    [Fact]
    public void AmbiguousExistingClaimKeys_is_empty_for_disjoint_volume_ids()
    {
        var a = WorkloadWith("zwave-js", volumes: new[] { Volume("state") });
        var b = WorkloadWith("zwave-ui", volumes: new[] { Volume("cache") });

        WorkloadDeploymentParameters.AmbiguousExistingClaimKeys(DeploymentWith(a, b))
            .Should().BeEmpty("disjoint volume ids across workloads are never ambiguous (the common case)");
    }

    [Fact]
    public async Task Apply_refuses_a_shared_volumeId_existingClaim_for_all_workloads_declaring_it()
    {
        var pluginInstanceId = Guid.NewGuid();
        var a = WorkloadWith("zwave-js", volumes: new[] { Volume("state") });
        var b = WorkloadWith("zwave-ui", volumes: new[] { Volume("state") });
        var deployment = DeploymentWith(a, b);

        var repo = new StubRepository();
        var aRow = repo.Seed(pluginInstanceId, "zwave", "zwave-js");
        var bRow = repo.Seed(pluginInstanceId, "zwave", "zwave-ui");
        var lifecycle = new RecordingLifecycle();

        var all = new Dictionary<string, string?> { ["existingClaim.state"] = "reeve-wl-zwave-zwave-js-state-abc12345" };

        await WorkloadDeploymentParameters.ApplyDeploymentParametersAsync(
            repo, lifecycle, pluginInstanceId, deployment, all, await CandidateMapAsync(repo, pluginInstanceId, deployment, all), NullLogger.Instance, CancellationToken.None);

        lifecycle.Calls[aRow.Id].Should().NotContainKey("existingClaim.state",
            "an ambiguous shared-volume-id existingClaim is refused (never routed to workload A)");
        lifecycle.Calls[bRow.Id].Should().NotContainKey("existingClaim.state",
            "an ambiguous shared-volume-id existingClaim is refused (never routed to workload B)");
    }

    [Fact]
    public async Task Apply_still_routes_a_unique_volumeId_existingClaim_when_another_id_is_shared()
    {
        var pluginInstanceId = Guid.NewGuid();
        var a = WorkloadWith("zwave-js", volumes: new[] { Volume("state"), Volume("unique-a") });
        var b = WorkloadWith("zwave-ui", volumes: new[] { Volume("state") });
        var deployment = DeploymentWith(a, b);

        var repo = new StubRepository();
        var aRow = repo.Seed(pluginInstanceId, "zwave", "zwave-js");
        repo.Seed(pluginInstanceId, "zwave", "zwave-ui");
        var lifecycle = new RecordingLifecycle();

        var all = new Dictionary<string, string?>
        {
            ["existingClaim.state"] = "reeve-wl-shared",
            ["existingClaim.unique-a"] = "reeve-wl-unique",
        };

        await WorkloadDeploymentParameters.ApplyDeploymentParametersAsync(
            repo, lifecycle, pluginInstanceId, deployment, all, await CandidateMapAsync(repo, pluginInstanceId, deployment, all), NullLogger.Instance, CancellationToken.None);

        lifecycle.Calls[aRow.Id].Should().NotContainKey("existingClaim.state", "the shared id is refused");
        lifecycle.Calls[aRow.Id].Should().ContainKey("existingClaim.unique-a",
            "a workload's unique-volume existingClaim still routes even when another id is shared");
    }

    [Fact]
    public void FilterAmbiguousRestoreBindings_drops_only_the_ambiguous_existingClaim_keys()
    {
        var a = WorkloadWith("zwave-js", parameters: new[] { Param("devicePath") },
            volumes: new[] { Volume("state"), Volume("unique-a") });
        var b = WorkloadWith("zwave-ui", volumes: new[] { Volume("state") });
        var deployment = DeploymentWith(a, b);
        var all = new Dictionary<string, string?>
        {
            ["existingClaim.state"] = "reeve-wl-shared",
            ["existingClaim.unique-a"] = "reeve-wl-unique",
            ["devicePath"] = "/dev/ttyUSB0",
        };

        var filtered = WorkloadDeploymentParameters.FilterAmbiguousRestoreBindings(deployment, all);

        filtered.Should().NotContainKey("existingClaim.state", "the ambiguous key is dropped before materialize");
        filtered.Should().ContainKey("existingClaim.unique-a").WhoseValue.Should().Be("reeve-wl-unique");
        filtered.Should().ContainKey("devicePath").WhoseValue.Should().Be("/dev/ttyUSB0");
    }

    [Fact]
    public void FilterAmbiguousRestoreBindings_is_a_passthrough_when_no_key_is_ambiguous()
    {
        var a = WorkloadWith("zwave-js", volumes: new[] { Volume("state") });
        var b = WorkloadWith("zwave-ui", volumes: new[] { Volume("cache") });
        var all = new Dictionary<string, string?> { ["existingClaim.state"] = "reeve-wl-a", ["existingClaim.cache"] = "reeve-wl-b" };

        var deployment = DeploymentWith(a, b);
        WorkloadDeploymentParameters.FilterAmbiguousRestoreBindings(deployment, all)
            .Should().BeEquivalentTo(all, "disjoint volume ids are never ambiguous — the map is unchanged");
    }

    [Fact]
    public async Task Materialize_with_the_ambiguity_filtered_map_does_NOT_preset_the_hold_for_a_shared_volumeId()
    {
        var pluginInstanceId = Guid.NewGuid();
        var a = WorkloadWith("zwave-js", volumes: new[] { Volume("state") });
        var b = WorkloadWith("zwave-ui", volumes: new[] { Volume("state") });
        var deployment = DeploymentWith(a, b);
        var rawInstallParams = new Dictionary<string, string?> { ["existingClaim.state"] = "reeve-wl-zwave-zwave-js-state-abc12345" };

        var h = new RealLifecycleHarness();
        h.Context.Seed(pluginInstanceId, "zwave", deployment);
        var lifecycle = h.Build();

        var filtered = WorkloadDeploymentParameters.FilterAmbiguousRestoreBindings(deployment, rawInstallParams);
        await lifecycle.MaterializeAsync(h.Install(pluginInstanceId) with
        {
            Parameters = filtered,
            SuppressReconcileNudge = true,
        });

        var rows = await h.Repository.ListByPluginInstanceAsync(pluginInstanceId);
        rows.Should().NotBeEmpty().And.OnlyContain(r => !r.RestoreBindingUnresolved,
            "with the ambiguity-filtered map the hold is NOT pre-set for the shared-volume workloads — no permanent PendingConfiguration wedge");
    }

    [Fact]
    public async Task Materialize_still_presets_the_hold_for_a_NON_ambiguous_restore()
    {
        var pluginInstanceId = Guid.NewGuid();
        var workload = WorkloadWith("zwave-js", volumes: new[] { Volume("state") });
        var deployment = DeploymentWith(workload);
        var rawInstallParams = new Dictionary<string, string?> { ["existingClaim.state"] = "reeve-wl-zwave-zwave-js-state-abc12345" };

        var h = new RealLifecycleHarness();
        h.Context.Seed(pluginInstanceId, "zwave", deployment);
        var lifecycle = h.Build();

        var filtered = WorkloadDeploymentParameters.FilterAmbiguousRestoreBindings(deployment, rawInstallParams);
        await lifecycle.MaterializeAsync(h.Install(pluginInstanceId) with
        {
            Parameters = filtered,
            SuppressReconcileNudge = true,
        });

        var row = (await h.Repository.ListByPluginInstanceAsync(pluginInstanceId)).Single();
        row.RestoreBindingUnresolved.Should().BeTrue(
            "a non-ambiguous restore still pre-sets the hold (the race guard is preserved)");
    }

    [Fact]
    public async Task Apply_surfaces_the_ambiguous_restore_refusal_on_the_instance_state()
    {
        var pluginInstanceId = Guid.NewGuid();
        var a = WorkloadWith("zwave-js", volumes: new[] { Volume("state") });
        var b = WorkloadWith("zwave-ui", volumes: new[] { Volume("state") });
        var deployment = DeploymentWith(a, b);

        var repo = new StubRepository();
        var aRow = repo.Seed(pluginInstanceId, "zwave", "zwave-js");
        repo.Seed(pluginInstanceId, "zwave", "zwave-ui");
        var lifecycle = new RecordingLifecycle();

        var all = new Dictionary<string, string?> { ["existingClaim.state"] = "reeve-wl-zwave-zwave-js-state-abc12345" };

        await WorkloadDeploymentParameters.ApplyDeploymentParametersAsync(
            repo, lifecycle, pluginInstanceId, deployment, all, await CandidateMapAsync(repo, pluginInstanceId, deployment, all), NullLogger.Instance, CancellationToken.None);

        var stamped = await repo.GetByIdAsync(aRow.Id);
        stamped!.StateMessage.Should().Contain("shared by more than one workload",
            "the ambiguous-restore refusal is surfaced on the instance state, not just a warning log");
    }

    [Fact]
    public async Task A_creation_that_restores_a_volume_id_of_two_workloads_is_refused_and_stores_nothing()
    {
        var pluginInstanceId = Guid.NewGuid();
        var deployment = DeploymentWith(
            WorkloadWith("zwave-js", volumes: new[] { Volume("state") }),
            WorkloadWith("zwave-ui", volumes: new[] { Volume("state") }));
        var repo = new StubRepository();
        repo.Seed(pluginInstanceId, "zwave", "zwave-js");
        repo.Seed(pluginInstanceId, "zwave", "zwave-ui");
        var lifecycle = new RecordingLifecycle();
        var all = new Dictionary<string, string?> { ["existingClaim.state"] = "reeve-wl-zwave-zwave-js-state-abc12345" };

        var store = () => WorkloadDeploymentParameters.StoreCreationParametersAsync(
            repo, lifecycle, pluginInstanceId, deployment, all, CancellationToken.None);

        (await store.Should().ThrowAsync<WorkloadParameterValidationException>())
            .WithMessage("*existingClaim.state*shared by more than one workload*");
        lifecycle.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task Apply_calls_SetParameters_per_workload_with_the_correctly_filtered_subset()
    {
        var pluginInstanceId = Guid.NewGuid();
        var jsWorkload = WorkloadWith("zwave-js", parameters: new[] { Param("devicePath") }, volumes: new[] { Volume("state") });
        var uiWorkload = WorkloadWith("zwave-ui", parameters: new[] { Param("theme") });
        var deployment = DeploymentWith(jsWorkload, uiWorkload);

        var repo = new StubRepository();
        var jsRow = repo.Seed(pluginInstanceId, "zwave", "zwave-js");
        var uiRow = repo.Seed(pluginInstanceId, "zwave", "zwave-ui");
        var lifecycle = new RecordingLifecycle();

        var all = new Dictionary<string, string?>
        {
            ["devicePath"] = "/dev/ttyUSB0",
            ["theme"] = "dark",
            ["existingClaim.state"] = "reeve-wl-zwave-zwave-js-state-abc12345",
        };

        await WorkloadDeploymentParameters.ApplyDeploymentParametersAsync(
            repo, lifecycle, pluginInstanceId, deployment, all, await CandidateMapAsync(repo, pluginInstanceId, deployment, all), NullLogger.Instance, CancellationToken.None);

        lifecycle.Calls.Should().ContainKey(jsRow.Id);
        lifecycle.Calls[jsRow.Id].Should().BeEquivalentTo(new Dictionary<string, string?>
        {
            ["devicePath"] = "/dev/ttyUSB0",
            ["existingClaim.state"] = "reeve-wl-zwave-zwave-js-state-abc12345",
        }, "the js workload gets its declared param + its own volume's existingClaim, not the ui param");

        lifecycle.Calls.Should().ContainKey(uiRow.Id);
        lifecycle.Calls[uiRow.Id].Should().BeEquivalentTo(new Dictionary<string, string?>
        {
            ["theme"] = "dark",
        }, "the ui workload gets only its declared param — never the js param or the js volume's existingClaim");
    }

    [Fact]
    public async Task Apply_does_not_pass_a_parameter_a_workload_does_not_declare()
    {
        var pluginInstanceId = Guid.NewGuid();
        var workload = WorkloadWith("zwave-js", parameters: new[] { Param("devicePath") });
        var deployment = DeploymentWith(workload);

        var repo = new StubRepository();
        var row = repo.Seed(pluginInstanceId, "zwave", "zwave-js");
        var lifecycle = new RecordingLifecycle();

        var all = new Dictionary<string, string?>
        {
            ["devicePath"] = "/dev/ttyUSB0",
            ["undeclaredParam"] = "whatever",
        };

        await WorkloadDeploymentParameters.ApplyDeploymentParametersAsync(
            repo, lifecycle, pluginInstanceId, deployment, all, await CandidateMapAsync(repo, pluginInstanceId, deployment, all), NullLogger.Instance, CancellationToken.None);

        lifecycle.Calls[row.Id].Should().NotContainKey("undeclaredParam",
            "an undeclared param is filtered out so SetParameters never rejects/throws on it");
        lifecycle.Calls[row.Id].Should().ContainKey("devicePath");
    }

    [Fact]
    public async Task Apply_isolates_a_SetParameters_throw_for_one_workload_and_still_processes_the_rest()
    {
        var pluginInstanceId = Guid.NewGuid();
        var badWorkload = WorkloadWith("zwave-js", parameters: new[] { Param("devicePath") });
        var goodWorkload = WorkloadWith("zwave-ui", parameters: new[] { Param("theme") });
        var deployment = DeploymentWith(badWorkload, goodWorkload);

        var repo = new StubRepository();
        var badRow = repo.Seed(pluginInstanceId, "zwave", "zwave-js");
        var goodRow = repo.Seed(pluginInstanceId, "zwave", "zwave-ui");
        var lifecycle = new RecordingLifecycle { ThrowForInstance = badRow.Id };

        var all = new Dictionary<string, string?> { ["devicePath"] = "/dev/ttyUSB0", ["theme"] = "dark" };

        var candidates = await CandidateMapAsync(repo, pluginInstanceId, deployment, all);
        var act = () => WorkloadDeploymentParameters.ApplyDeploymentParametersAsync(
            repo, lifecycle, pluginInstanceId, deployment, all, candidates, NullLogger.Instance, CancellationToken.None);

        await act.Should().NotThrowAsync(
            "a SetParameters failure for one workload must never fail the already-committed install");
        lifecycle.Calls.Should().ContainKey(goodRow.Id,
            "the other workloads must still be processed after one throws");
        lifecycle.Calls[goodRow.Id].Should().ContainKey("theme");
    }

    [Fact]
    public async Task Apply_writes_the_parameters_after_losing_the_row_to_a_concurrent_writer()
    {
        var pluginInstanceId = Guid.NewGuid();
        var deployment = DeploymentWith(WorkloadWith("zwave-js", parameters: new[] { Param("devicePath") }));

        var repo = new StubRepository();
        var row = repo.Seed(pluginInstanceId, "zwave", "zwave-js");
        var lifecycle = new RecordingLifecycle { LostRacesBeforeSuccess = 1 };
        var all = new Dictionary<string, string?> { ["devicePath"] = "/dev/ttyUSB0" };

        var applied = await WorkloadDeploymentParameters.ApplyDeploymentParametersAsync(
            repo, lifecycle, pluginInstanceId, deployment, all, await CandidateMapAsync(repo, pluginInstanceId, deployment, all), NullLogger.Instance, CancellationToken.None);

        lifecycle.Calls[row.Id].Should().ContainKey("devicePath", "the operator's values must land despite the lost race");
        applied.Should().Contain("zwave-js");
        repo.ReloadCalls.Should().BeGreaterThan(0, "a retry on the stale tracked row would lose the same way again");
    }

    [Fact]
    public async Task Apply_gives_up_without_failing_the_install_when_the_row_keeps_being_lost()
    {
        var pluginInstanceId = Guid.NewGuid();
        var deployment = DeploymentWith(WorkloadWith("zwave-js", parameters: new[] { Param("devicePath") }));

        var repo = new StubRepository();
        repo.Seed(pluginInstanceId, "zwave", "zwave-js");
        var lifecycle = new RecordingLifecycle { LostRacesBeforeSuccess = int.MaxValue };
        var all = new Dictionary<string, string?> { ["devicePath"] = "/dev/ttyUSB0" };

        var candidates = await CandidateMapAsync(repo, pluginInstanceId, deployment, all);
        IReadOnlySet<string>? applied = null;
        var act = async () => applied = await WorkloadDeploymentParameters.ApplyDeploymentParametersAsync(
            repo, lifecycle, pluginInstanceId, deployment, all, candidates, NullLogger.Instance, CancellationToken.None);

        await act.Should().NotThrowAsync("the already-committed install must not 500");
        applied.Should().BeEmpty("nothing was written, so no binding change may be audited");
        lifecycle.SetParametersAttempts.Should().BeLessThan(10, "the retry is bounded");
    }

    [Fact]
    public async Task Apply_surfaces_a_restore_binding_failure_by_parking_the_workload_not_deploying_fresh()
    {
        var pluginInstanceId = Guid.NewGuid();
        var restoreWorkload = WorkloadWith("zwave-js", parameters: new[] { Param("devicePath") }, volumes: new[] { Volume("state") });
        var goodWorkload = WorkloadWith("zwave-ui", parameters: new[] { Param("theme") });
        var deployment = DeploymentWith(restoreWorkload, goodWorkload);

        var repo = new StubRepository();
        var restoreRow = repo.Seed(pluginInstanceId, "zwave", "zwave-js");
        var goodRow = repo.Seed(pluginInstanceId, "zwave", "zwave-ui");
        var lifecycle = new RecordingLifecycle { ThrowForInstance = restoreRow.Id };

        var all = new Dictionary<string, string?>
        {
            ["devicePath"] = "/dev/ttyUSB0",
            ["existingClaim.state"] = "reeve-wl-zwave-zwave-js-state-abc12345",
            ["theme"] = "dark",
        };

        var candidates = await CandidateMapAsync(repo, pluginInstanceId, deployment, all);
        var act = () => WorkloadDeploymentParameters.ApplyDeploymentParametersAsync(
            repo, lifecycle, pluginInstanceId, deployment, all, candidates, NullLogger.Instance, CancellationToken.None);

        await act.Should().NotThrowAsync("the already-committed install must not 500");

        var parked = await repo.GetByIdAsync(restoreRow.Id);
        parked!.State.Should().Be(WorkloadInstanceState.PendingConfiguration,
            "a restore-binding failure parks the row non-deployed (never a silent fresh deploy)");
        parked.StateReason.Should().Be(WorkloadStateReason.ConfigRequired);
        parked.StateMessage.Should().Contain("Restore", "the operator sees WHY it did not deploy");
        parked.RestoreBindingUnresolved.Should().BeTrue(
            "the DURABLE hold — the reconcile apply gate honours this flag so a ZERO-required-param restore " +
            "workload is never deployed fresh (the unresolved required params alone are not a reliable hold)");
        parked.StateMessage.Should().Contain("Uninstall",
            "the ONLY remediation is uninstall+reinstall — a restore binding cannot be re-supplied");

        lifecycle.Calls.Should().ContainKey(goodRow.Id, "the benign workload still proceeds");
        lifecycle.Calls[goodRow.Id].Should().ContainKey("theme");
    }

    [Fact]
    public async Task Apply_stamps_the_restore_reason_on_the_reloaded_row_not_the_stale_tracked_one()
    {
        var pluginInstanceId = Guid.NewGuid();
        var restoreWorkload = WorkloadWith("zwave-js", parameters: new[] { Param("devicePath") }, volumes: new[] { Volume("state") });
        var deployment = DeploymentWith(restoreWorkload);

        var repo = new StubRepository();
        var restoreRow = repo.Seed(pluginInstanceId, "zwave", "zwave-js");
        repo.StaleOnGetById = restoreRow.Id;
        var lifecycle = new RecordingLifecycle { ThrowForInstance = restoreRow.Id };

        var all = new Dictionary<string, string?>
        {
            ["devicePath"] = "/dev/ttyUSB0",
            ["existingClaim.state"] = "reeve-wl-zwave-zwave-js-state-abc12345",
        };

        var candidates = await CandidateMapAsync(repo, pluginInstanceId, deployment, all);
        await WorkloadDeploymentParameters.ApplyDeploymentParametersAsync(
            repo, lifecycle, pluginInstanceId, deployment, all, candidates, NullLogger.Instance, CancellationToken.None);

        repo.LastUpdated.Should().BeSameAs(restoreRow, "the stamp is persisted from the re-read row, whose version token is current");
        restoreRow.State.Should().Be(WorkloadInstanceState.PendingConfiguration);
        restoreRow.StateMessage.Should().Contain("Restore");
    }

    [Fact]
    public async Task Apply_keeps_the_restore_hold_durable_when_the_cosmetic_reason_write_faults()
    {
        var pluginInstanceId = Guid.NewGuid();
        var restoreWorkload = WorkloadWith("zwave-js", parameters: new[] { Param("devicePath") }, volumes: new[] { Volume("state") });
        var deployment = DeploymentWith(restoreWorkload);

        var repo = new StubRepository();
        var restoreRow = repo.Seed(pluginInstanceId, "zwave", "zwave-js");
        var lifecycle = new RecordingLifecycle { ThrowForInstance = restoreRow.Id };
        repo.ThrowOnUpdateForInstance = restoreRow.Id;

        var all = new Dictionary<string, string?>
        {
            ["devicePath"] = "/dev/ttyUSB0",
            ["existingClaim.state"] = "reeve-wl-zwave-zwave-js-state-abc12345",
        };

        var candidates = await CandidateMapAsync(repo, pluginInstanceId, deployment, all);
        var act = () => WorkloadDeploymentParameters.ApplyDeploymentParametersAsync(
            repo, lifecycle, pluginInstanceId, deployment, all, candidates, NullLogger.Instance, CancellationToken.None);

        await act.Should().NotThrowAsync("the already-committed install must not 500 even when the cosmetic write faults");

        repo.AtomicHoldCalls.Should().BeGreaterThan(0, "the durable hold is persisted via the dedicated atomic write");

        var parked = await repo.GetByIdAsync(restoreRow.Id);
        parked!.RestoreBindingUnresolved.Should().BeTrue(
            "the DURABLE hold survives a transient fault on the cosmetic reason-stamp write — the flag no longer " +
            "hinges on one unretried best-effort change-tracked write, so a rejected restore never silently deploys fresh");
    }

    [Fact]
    public async Task Apply_treats_a_benign_optional_param_failure_as_log_only_no_park_reason()
    {
        var pluginInstanceId = Guid.NewGuid();
        var workload = WorkloadWith("zwave-js", parameters: new[] { Param("theme") });
        var deployment = DeploymentWith(workload);

        var repo = new StubRepository();
        var row = repo.Seed(pluginInstanceId, "zwave", "zwave-js");
        var lifecycle = new RecordingLifecycle { ThrowForInstance = row.Id };

        var all = new Dictionary<string, string?> { ["theme"] = "dark" };

        await WorkloadDeploymentParameters.ApplyDeploymentParametersAsync(
            repo, lifecycle, pluginInstanceId, deployment, all, await CandidateMapAsync(repo, pluginInstanceId, deployment, all), NullLogger.Instance, CancellationToken.None);

        var after = await repo.GetByIdAsync(row.Id);
        after!.StateMessage.Should().NotContain("Restore",
            "a benign optional-param failure is not a restore failure — no restore-failure reason is stamped");
        after.RestoreBindingUnresolved.Should().BeFalse(
            "a benign optional-param failure must NOT set the restore-unresolved hold (it would wrongly block a fresh deploy)");
    }

    [Fact]
    public async Task Apply_ignores_a_cancelled_token_and_still_processes_every_workload()
    {
        var pluginInstanceId = Guid.NewGuid();
        var jsWorkload = WorkloadWith("zwave-js", parameters: new[] { Param("devicePath") });
        var uiWorkload = WorkloadWith("zwave-ui", parameters: new[] { Param("theme") });
        var deployment = DeploymentWith(jsWorkload, uiWorkload);

        var repo = new StubRepository();
        var jsRow = repo.Seed(pluginInstanceId, "zwave", "zwave-js");
        var uiRow = repo.Seed(pluginInstanceId, "zwave", "zwave-ui");
        var lifecycle = new RecordingLifecycle();

        var all = new Dictionary<string, string?> { ["devicePath"] = "/dev/ttyUSB0", ["theme"] = "dark" };

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var candidates = await CandidateMapAsync(repo, pluginInstanceId, deployment, all);
        var act = () => WorkloadDeploymentParameters.ApplyDeploymentParametersAsync(
            repo, lifecycle, pluginInstanceId, deployment, all, candidates, NullLogger.Instance, cts.Token);

        await act.Should().NotThrowAsync(
            "a cancelled request token must not turn the post-commit apply into an OperationCanceledException");
        lifecycle.Calls.Should().ContainKey(jsRow.Id, "the first workload is still configured despite the cancellation");
        lifecycle.Calls.Should().ContainKey(uiRow.Id, "the remaining workloads are still configured despite the cancellation");
        lifecycle.ObservedCancelledToken.Should().BeFalse(
            "the post-commit apply must decouple from the request token (CancellationToken.None) so a disconnect never aborts it");
    }

    [Fact]
    public async Task Apply_advances_a_required_param_workload_out_of_awaiting_configuration()
    {
        var pluginInstanceId = Guid.NewGuid();
        var workload = WorkloadWith("zwave-js", parameters: new[] { Param("devicePath", required: true) });
        var deployment = DeploymentWith(workload);

        var h = new RealLifecycleHarness();
        h.Context.Seed(pluginInstanceId, "zwave", deployment);
        var lifecycle = h.Build();

        await lifecycle.MaterializeAsync(h.Install(pluginInstanceId));
        var beforeRow = (await h.Repository.ListByPluginInstanceAsync(pluginInstanceId)).Single();
        beforeRow.State.Should().Be(WorkloadInstanceState.PendingConfiguration);
        beforeRow.GetResolvedParameters().Should().NotContainKey("devicePath",
            "precondition: the required parameter is unresolved before the wizard supplies it");

        await WorkloadDeploymentParameters.ApplyDeploymentParametersAsync(
            h.Repository, lifecycle, pluginInstanceId, deployment,
            new Dictionary<string, string?> { ["devicePath"] = "/dev/ttyUSB0" },
            await CandidateMapAsync(h.Repository, pluginInstanceId, deployment,
                new Dictionary<string, string?> { ["devicePath"] = "/dev/ttyUSB0" }),
            NullLogger.Instance, CancellationToken.None);

        var afterRow = (await h.Repository.ListByPluginInstanceAsync(pluginInstanceId)).Single();
        afterRow.GetResolvedParameters().Should().ContainKey("devicePath").WhoseValue.Should().Be("/dev/ttyUSB0",
            "the operator's deployment parameter is now resolved on the workload — it is no longer awaiting configuration");
    }

    private static readonly DateTimeOffset FixedNow = new(2026, 7, 17, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Unmask_retains_the_stored_secret_when_a_masked_password_is_resubmitted()
    {
        var workload = WorkloadWith("adapter", parameters: new[] { PasswordParam("apiToken"), Param("host") });
        var stored = new Dictionary<string, string?> { ["apiToken"] = "s3cr3t-real", ["host"] = "stored-host" };
        var incoming = new Dictionary<string, string?> { ["apiToken"] = "***", ["host"] = "new-host" };

        var result = WorkloadDeploymentParameters.UnmaskRetainedSecretsForWorkload(workload, stored, incoming);

        result["apiToken"].Should().Be("s3cr3t-real",
            "an untouched masked password retains the stored secret — the '***' literal is never persisted");
        result["host"].Should().Be("new-host", "a non-secret value passes verbatim (a real edit still applies)");
    }

    [Fact]
    public void Unmask_accepts_a_changed_password_verbatim()
    {
        var workload = WorkloadWith("adapter", parameters: new[] { PasswordParam("apiToken") });
        var stored = new Dictionary<string, string?> { ["apiToken"] = "old-secret" };
        var incoming = new Dictionary<string, string?> { ["apiToken"] = "brand-new-secret" };

        WorkloadDeploymentParameters.UnmaskRetainedSecretsForWorkload(workload, stored, incoming)["apiToken"]
            .Should().Be("brand-new-secret", "an operator-typed new secret (not the mask) overrides the stored one");
    }

    [Fact]
    public void Unmask_drops_a_masked_password_with_no_stored_value_so_the_literal_is_never_written()
    {
        var workload = WorkloadWith("adapter", parameters: new[] { PasswordParam("apiToken") });
        var stored = new Dictionary<string, string?>();
        var incoming = new Dictionary<string, string?> { ["apiToken"] = "***" };

        WorkloadDeploymentParameters.UnmaskRetainedSecretsForWorkload(workload, stored, incoming)
            .Should().NotContainKey("apiToken",
                "with nothing stored the mask literal is dropped, never persisted as the secret");
    }

    [Fact]
    public void Unmask_is_a_passthrough_for_a_workload_with_no_password_params()
    {
        var workload = WorkloadWith("matter-adapter", parameters: new[] { Param("radioTcpEndpoint"), Param("backboneSubnet") });
        var incoming = new Dictionary<string, string?>
        {
            ["radioTcpEndpoint"] = "192.0.2.51:6638",
            ["backboneSubnet"] = "192.0.2.0/24",
        };

        WorkloadDeploymentParameters.UnmaskRetainedSecretsForWorkload(workload, new Dictionary<string, string?>(), incoming)
            .Should().BeEquivalentTo(incoming, "a workload with no secrets is byte-unchanged (the Matter path)");
    }

    [Fact]
    public void Unmask_retains_the_stored_value_of_a_NON_password_param_posted_as_the_mask()
    {
        var workload = WorkloadWith("adapter", parameters: new[] { Param("host") });
        var stored = new Dictionary<string, string?> { ["extraParam"] = "real-value", ["host"] = "stored-host" };
        var incoming = new Dictionary<string, string?> { ["extraParam"] = "***", ["host"] = "new-host" };

        var result = WorkloadDeploymentParameters.UnmaskRetainedSecretsForWorkload(workload, stored, incoming);

        result["extraParam"].Should().Be(
            "real-value",
            "the read path masked it, so the sentinel means 'unchanged' for EVERY parameter — not only a password");
        result["host"].Should().Be("new-host", "a real edit still applies");
    }

    [Fact]
    public async Task Apply_unmasks_a_resubmitted_password_against_the_stored_secret_on_update()
    {
        var pluginInstanceId = Guid.NewGuid();
        var workload = WorkloadWith("adapter", parameters: new[] { PasswordParam("apiToken"), Param("host") });
        var deployment = DeploymentWith(workload);

        var repo = new StubRepository();
        var row = repo.Seed(pluginInstanceId, "adapter-plugin", "adapter");
        row.SetResolvedParameters(
            new Dictionary<string, string?> { ["apiToken"] = "s3cr3t-real", ["host"] = "stored-host" }, FixedNow);
        var lifecycle = new RecordingLifecycle();

        var all = new Dictionary<string, string?> { ["apiToken"] = "***", ["host"] = "new-host" };

        await WorkloadDeploymentParameters.ApplyDeploymentParametersAsync(
            repo, lifecycle, pluginInstanceId, deployment, all, await CandidateMapAsync(repo, pluginInstanceId, deployment, all), NullLogger.Instance, CancellationToken.None);

        lifecycle.Calls[row.Id]["apiToken"].Should().Be("s3cr3t-real",
            "an untouched masked password is un-masked to the stored secret before SetParameters (never '***')");
        lifecycle.Calls[row.Id]["host"].Should().Be("new-host", "a changed non-secret value still applies on update");
    }

    [Fact]
    public async Task Apply_forwards_only_submitted_parameters_not_the_merged_candidate()
    {
        var pluginInstanceId = Guid.NewGuid();
        var workload = WorkloadWith("adapter", parameters: [Param("host"), Param("logLevel")]);
        var deployment = DeploymentWith(workload);
        var repo = new StubRepository();
        var row = repo.Seed(pluginInstanceId, "adapter-plugin", "adapter");
        row.SetResolvedParameters(new Dictionary<string, string?> { ["host"] = "existing-host" }, FixedNow);
        var lifecycle = new RecordingLifecycle();
        IReadOnlyDictionary<string, string?> submitted = new Dictionary<string, string?> { ["logLevel"] = "trace" };

        var candidates = await CandidateMapAsync(repo, pluginInstanceId, deployment, submitted);
        candidates["adapter"].Candidate.Should().ContainKey("host");

        await WorkloadDeploymentParameters.ApplyDeploymentParametersAsync(
            repo, lifecycle, pluginInstanceId, deployment, submitted, candidates, NullLogger.Instance, CancellationToken.None);

        lifecycle.Calls[row.Id].Should().ContainKey("logLevel").WhoseValue.Should().Be("trace");
        lifecycle.Calls[row.Id].Should().NotContainKey("host",
            "the candidate is for permission and validation; applying it would turn a partial update into a full rewrite");
    }

    private static DeploymentManifest DeploymentWith(params WorkloadManifest[] workloads)
        => new() { SchemaVersion = 1, Workloads = workloads };

    private static WorkloadManifest WorkloadWith(
        string id,
        IReadOnlyList<WorkloadParameter>? parameters = null,
        IReadOnlyList<WorkloadVolume>? volumes = null,
        WorkloadPrivileges? privileges = null) => new()
        {
            Id = id,
            DisplayName = id,
            Image = new WorkloadImage { Ref = "registry.example/" + id, Digest = "sha256:" + new string('a', 64) },
            Kind = WorkloadKind.SingleNode,
            Health = new WorkloadHealth { Mode = WorkloadHealthMode.Container },
            Parameters = parameters ?? Array.Empty<WorkloadParameter>(),
            Volumes = volumes ?? Array.Empty<WorkloadVolume>(),
            Privileges = privileges,
        };

    private static WorkloadPrivileges PrivilegesWithDeviceSlot(string parameter, int maxCount) => new()
    {
        Devices = new[] { new WorkloadDevice { Parameter = parameter, MaxCount = maxCount } },
    };

    private static WorkloadParameter Param(string name, bool required = false) => new()
    {
        Name = name,
        Type = name == "devicePath" ? WorkloadParameterType.DevicePath : WorkloadParameterType.Text,
        Required = required,
    };

    private static WorkloadParameter PasswordParam(string name) => new()
    {
        Name = name,
        Type = WorkloadParameterType.Password,
        Required = false,
    };

    private static WorkloadVolume Volume(string id) => new()
    {
        Id = id,
        MountPath = "/data/" + id,
        Size = "1Gi",
        Criticality = VolumeCriticality.Critical,
    };

    private sealed class RecordingLifecycle : IWorkloadLifecycleService
    {
        public Task<WorkloadForgetResult> ForgetAsync(
            Guid workloadInstanceId, Guid? actingUserId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Dictionary<Guid, IReadOnlyDictionary<string, string?>> Calls { get; } = new();
        public Guid? ThrowForInstance { get; set; }

        public int LostRacesBeforeSuccess { get; set; }

        public int SetParametersAttempts { get; private set; }

        public bool ObservedCancelledToken { get; private set; }

        public Task<WorkloadMaterializeResult> MaterializeAsync(WorkloadGroupInstall install, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task SuspendAsync(Guid moduleInstanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task ResumeAsync(Guid moduleInstanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<WorkloadGroupAdoptOutcome> AdoptGroupAsync(
            string moduleId, string sourceKey, string? installedVersion, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> PinAttachmentAsync(
            Guid workloadInstanceId, WorkloadAttachmentPin? pin, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task SetParametersAsync(Guid workloadInstanceId, IReadOnlyDictionary<string, string?> resolvedParameters, CancellationToken cancellationToken = default)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                ObservedCancelledToken = true;
            }

            SetParametersAttempts++;
            if (LostRacesBeforeSuccess > 0)
            {
                LostRacesBeforeSuccess--;
                throw new WorkloadConcurrencyConflictException($"Workload instance {workloadInstanceId} was written by someone else.")
                {
                    EntityId = workloadInstanceId,
                };
            }

            if (ThrowForInstance == workloadInstanceId)
            {
                throw new InvalidOperationException("SetParameters failed (test)");
            }

            Calls[workloadInstanceId] = new Dictionary<string, string?>(resolvedParameters, StringComparer.Ordinal);
            return Task.CompletedTask;
        }

        public Task BeginUninstallAsync(Guid pluginInstanceId, WorkloadRetention retention, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<bool> CompleteTeardownAsync(WorkloadInstance instance, CancellationToken cancellationToken = default)
            => Task.FromResult(true);
    }

    private sealed class StubRepository : IWorkloadInstanceRepository
    {
        private static readonly DateTimeOffset Now = new(2026, 7, 7, 12, 0, 0, TimeSpan.Zero);
        private readonly Dictionary<Guid, WorkloadInstance> store = new();
        private readonly Dictionary<Guid, int> storedVersion = new();
        private readonly ConditionalWeakTable<WorkloadInstance, StrongBox<int>> held = new();

        public Guid? ThrowOnUpdateForInstance { get; set; }

        public int AtomicHoldCalls { get; private set; }

        public WorkloadInstance Seed(Guid pluginInstanceId, string pluginTypeId, string workloadId)
        {
            var instance = WorkloadInstance.Create(Guid.NewGuid(), pluginInstanceId, pluginTypeId, workloadId, Now);
            Store(instance);
            return instance;
        }

        private void Store(WorkloadInstance instance)
        {
            store[instance.Id] = instance;
            storedVersion.TryAdd(instance.Id, 0);
            held.AddOrUpdate(instance, new StrongBox<int>(storedVersion[instance.Id]));
        }

        public Guid? StaleOnGetById { get; set; }

        public WorkloadInstance? LastUpdated { get; private set; }

        public Task<WorkloadInstance?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
        {
            if (StaleOnGetById == id && store.TryGetValue(id, out var current))
            {
                var snapshot = WorkloadInstance.Create(current.Id, current.GroupInstanceId, current.GroupId, current.WorkloadId, Now);
                held.AddOrUpdate(snapshot, new StrongBox<int>(0));
                return Task.FromResult<WorkloadInstance?>(snapshot);
            }

            return Task.FromResult(store.TryGetValue(id, out var i) ? i : null);
        }

        public int ReloadCalls { get; private set; }

        public Task<WorkloadInstance?> ReloadAsync(Guid id, CancellationToken cancellationToken = default)
        {
            ReloadCalls++;
            if (store.TryGetValue(id, out var i))
            {
                held.AddOrUpdate(i, new StrongBox<int>(storedVersion[id]));
            }

            return Task.FromResult(store.TryGetValue(id, out var row) ? row : null);
        }

        public Task<WorkloadInstance?> GetByWorkloadAsync(Guid pluginInstanceId, string workloadId, CancellationToken cancellationToken = default)
            => Task.FromResult<WorkloadInstance?>(store.Values.FirstOrDefault(
                i => i.GroupInstanceId == pluginInstanceId && i.WorkloadId == (workloadId ?? string.Empty).Trim()));

        public Task<IReadOnlyList<WorkloadInstance>> ListByPluginInstanceAsync(Guid pluginInstanceId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<WorkloadInstance>>(
                store.Values.Where(i => i.GroupInstanceId == pluginInstanceId).OrderBy(i => i.WorkloadId, StringComparer.Ordinal).ToList());

        public Task<IReadOnlyList<WorkloadInstance>> ListByStateAsync(WorkloadInstanceState state, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<WorkloadInstance>>(store.Values.Where(i => i.State == state).ToList());

        public Task<IReadOnlyList<WorkloadInstance>> ListAllAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<WorkloadInstance>>(store.Values.ToList());

        public Task<IReadOnlyDictionary<WorkloadInstanceState, int>> CountByStateAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyDictionary<WorkloadInstanceState, int>>(
                store.Values.GroupBy(i => i.State).ToDictionary(g => g.Key, g => g.Count()));

        public Task AddAsync(WorkloadInstance instance, CancellationToken cancellationToken = default) { Store(instance); return Task.CompletedTask; }

        public Task UpdateAsync(WorkloadInstance instance, CancellationToken cancellationToken = default)
        {
            if (ThrowOnUpdateForInstance == instance.Id)
            {
                throw new InvalidOperationException("simulated transient fault on the change-tracked cosmetic write");
            }

            if (!held.TryGetValue(instance, out var token) || token.Value != storedVersion.GetValueOrDefault(instance.Id))
            {
                throw new WorkloadConcurrencyConflictException($"Workload instance {instance.Id} was written by someone else.")
                {
                    EntityId = instance.Id,
                };
            }

            LastUpdated = instance;
            store[instance.Id] = instance;
            storedVersion[instance.Id]++;
            token.Value = storedVersion[instance.Id];
            return Task.CompletedTask;
        }

        public Task<bool> TrySetRestoreBindingUnresolvedAsync(
            Guid workloadInstanceId,
            DateTimeOffset nowUtc,
            CancellationToken cancellationToken = default)
        {
            AtomicHoldCalls++;

            if (!store.TryGetValue(workloadInstanceId, out var instance))
            {
                return Task.FromResult(false);
            }

            instance.SetRestoreBindingUnresolved(true, nowUtc);
            storedVersion[workloadInstanceId]++;
            return Task.FromResult(true);
        }

        public Task DeleteAsync(WorkloadInstance instance, CancellationToken cancellationToken = default) { store.Remove(instance.Id); return Task.CompletedTask; }
    }

    private sealed class RealLifecycleHarness
    {
        public FakeContextSource Context { get; } = new();
        public StubRepository Repository { get; } = new();
        public FakeClusterBus Bus { get; } = new();
        private static readonly DateTimeOffset Now = new(2026, 7, 7, 12, 0, 0, TimeSpan.Zero);

        public WorkloadGroupInstall Install(Guid pluginInstanceId) => new()
        {
            GroupInstanceId = pluginInstanceId,
            GroupId = Context.ModuleOf(pluginInstanceId),
            SourceKey = "local",
            Version = "1.0.0",
            RequirementsFingerprint = DeclaredRequirements.Fingerprint,
        };

        public IWorkloadLifecycleService Build()
        {
            var configuration = new ConfigurationBuilder().Build();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(configuration);
            services.AddSingleton<ISystemClock>(new FixedClock(Now));
            services.AddWorkloadEngineForTest(configuration);

            services.AddSingleton<IWorkloadDeploymentContextSource>(Context);
            services.AddSingleton<IWorkloadRequirementsService>(new DeclaredRequirements(Context.DeploymentOf));
            services.AddSingleton<IWorkloadGroupRepository>(new InMemoryWorkloadModuleRepository());
            services.AddSingleton<IWorkloadInstanceRepository>(Repository);
            services.AddSingleton<IWorkloadClusterBus>(Bus);
            services.AddSingleton<IWorkloadDeviceGroupSource>(
                new Reeve.Infrastructure.Workloads.NodeHardwareInventoryDeviceGroupSource(
                    new Reeve.Infrastructure.Tests.Workloads.FakeNodeHardwareInventoryStore(Now)));
            services.AddSingleton<IWorkloadClock>(new FixedClock(Now));

            return services.BuildServiceProvider().GetRequiredService<IWorkloadLifecycleService>();
        }

        public sealed class FixedClock(DateTimeOffset now) : ISystemClock, IWorkloadClock
        {
            public DateTimeOffset UtcNow => now;
        }
    }

    private sealed class FakeContextSource : IWorkloadDeploymentContextSource
    {
        private readonly Dictionary<Guid, string> moduleByInstance = new();
        private readonly Dictionary<string, DeploymentManifest> byModule = new(StringComparer.OrdinalIgnoreCase);

        public void Seed(Guid pluginInstanceId, string pluginTypeId, DeploymentManifest deployment)
        {
            moduleByInstance[pluginInstanceId] = pluginTypeId;
            byModule[pluginTypeId] = deployment;
        }

        public string ModuleOf(Guid pluginInstanceId) => moduleByInstance[pluginInstanceId];

        public DeploymentManifest? DeploymentOf(string moduleId) => byModule.GetValueOrDefault(moduleId);

        public Task<WorkloadDeploymentContext?> GetForGroupAsync(string moduleId, CancellationToken cancellationToken = default)
            => Task.FromResult(byModule.TryGetValue(moduleId, out var deployment)
                ? new WorkloadDeploymentContext { GroupId = moduleId, Deployment = deployment }
                : null);
    }
}
