using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.OwnedUnits;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Plugins.Workloads;
using Reeve.Workloads.Abstractions;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class IntegrationTestHostOwnedUnitsTests
{
    private readonly ReeveApiFactory factory;

    public IntegrationTestHostOwnedUnitsTests(ReeveApiFactory factory)
    {
        this.factory = factory;
    }

    [Fact]
    public async Task No_host_this_suite_builds_ever_wins_the_workloads_leadership()
    {
        var election = factory.Services.GetRequiredService<IWorkloadLeaderElection>();

        var leadership = await election.TryAcquireAsync(CancellationToken.None);

        leadership.Should().BeNull(
            "the library's runner starts the reconciler, the watch plane, the retained-volume scan and the repairs "
            + "only once it has won the election, and a real reconciler here mutates workload rows the tests are "
            + "asserting on — it drove a row judged Deploying to Failed, and a row driven non-mutable makes the "
            + "next install's SetParametersAsync throw into the install's best-effort swallow, so the operator's "
            + "parameters silently do not land while the install still returns 201");
    }

    [Fact]
    public void No_host_this_suite_builds_runs_the_orphaned_workload_sweep() =>
        factory.Services.GetServices<MaintenanceStepDefinition>().Should().NotContain(step => step.Step == typeof(WorkloadOrphansStep));

    [Fact]
    public void No_host_this_suite_builds_runs_the_plugin_artifact_store_repair() =>
        AdvertisedKinds().Should().NotContain(PluginArtifactStoreOwnedUnit.Key);

    [Fact]
    public void The_hosts_this_suite_builds_still_register_the_other_idempotent_units() =>
        AdvertisedKinds().Should().Contain([HelperTimeTickOwnedUnit.Key, WorkflowJournalReconcileOwnedUnit.Key]);

    private IReadOnlyList<string> AdvertisedKinds() =>
        factory.Services.GetRequiredService<IClusterCapabilities>().Current
            .Where(capability => capability.StartsWith(ClusterCapabilities.UnitPrefix, StringComparison.Ordinal))
            .Select(capability => capability[ClusterCapabilities.UnitPrefix.Length..])
            .ToList();
}
