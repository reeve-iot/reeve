using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.Bootstrap;
using Reeve.Infrastructure.Blueprints;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Discovery;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Cluster.ReplicaStatus;
using Reeve.Infrastructure.Cluster.OwnedUnits;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Onboarding;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.ConfigFlow;
using Reeve.Infrastructure.Secrets;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.Infrastructure.Plugins.Workloads;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.Infrastructure.Workloads.HostBootstrap;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class MovedUnitsTests(ClusterAcceptanceFactory factory)
{
    private static readonly string[] Moved =
    [
        WorkloadPresenceSweepOwnedUnit.Key,
        ObservationSweepOwnedUnit.Key,
        WorkflowJournalReconcileOwnedUnit.Key,
        HelperTimeTickOwnedUnit.Key,
        SystemPluginBootstrapOwnedUnit.Key,
        BlueprintRepositorySyncOwnedUnit.Key,
        WidgetRepositorySyncOwnedUnit.Key,
        TriggerHostOwnedUnit.Key,
        BabyMonitorEvaluatorOwnedUnit.Key,
        OAuthTokenRefreshOwnedUnit.Key,
        MatterBridgeLinkOwnedUnit.Key,
        AlertMaintenanceJob.Key,
        AlertDeliveryJob.Key,
        ClusterWorkloadAlertJob.Key,
        ReplicaStatusAlertJob.Key,
        ReplicaIdConflictAlertJob.Key,
        ConfigFlowReconciliationJob.Key,
        CommandCleanupJob.Key,
        DeviceModelRetentionJob.Key,
        OnboardingSessionMaintenanceJob.Key,
        SecretReferenceRefreshService.Key,
        ObjectStorageMigrationJob.Key,
        DiscoveryCleanupJob.Key,
        BlueprintValidationJob.Key,
        ResourceIndexSyncJob.Key,
        MediaPlanePathSweepJob.Key,
        DeviceHistoryOrphanSweepJob.Key,
        WorkloadStorageClassSeedJob.Key,
        PluginGrantRestoreJob.Key,
        TrustedKeysRevalidationJob.Key,
        DemoContentSeedRuns.Kind,
    ];

    [Fact]
    public async Task Each_moved_unit_runs_on_exactly_one_of_three_hosts()
    {
        await factory.PeersAsync();
        await factory.AssertAllServingAsync(TimeSpan.FromSeconds(60));
        var hosts = factory.Hosts;
        hosts.Should().HaveCount(3);

        await Waits.UntilAsync(() => Moved.All(kind => Holders(hosts, kind) == 1), "every moved unit is held by one host");

        for (var i = 0; i < 20; i++)
        {
            foreach (var kind in Moved)
            {
                Holders(hosts, kind).Should().Be(1, $"{kind} runs on one host at a time");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250));
        }
    }

    private static int Holders(IReadOnlyList<IServiceProvider> hosts, string kind) =>
        hosts.Count(host => host.GetRequiredService<HeldUnitKinds>().Snapshot().Contains(kind));
}
