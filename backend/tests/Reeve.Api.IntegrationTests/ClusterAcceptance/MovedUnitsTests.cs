using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.Blueprints;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Discovery;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Cluster.ReplicaStatus;
using Reeve.Infrastructure.Cluster.OwnedUnits;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Onboarding;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.ConfigFlow;
using Reeve.Infrastructure.Secrets;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.ObjectStorage.Migration;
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

        await Waits.UntilAsync(() => UnitKinds.RunOnAnyOfAsync(hosts, Moved), "every moved unit is held by one host");
        var before = await UnitKinds.OwnersAsync(factory.Services);

        for (var i = 0; i < 20; i++)
        {
            var now = await UnitKinds.OwnersAsync(factory.Services);
            foreach (var kind in Moved)
            {
                now.Should().ContainKey(kind).WhoseValue.Should().Be(before[kind], $"{kind} stays in the one tenure it has");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250));
        }
    }
}
