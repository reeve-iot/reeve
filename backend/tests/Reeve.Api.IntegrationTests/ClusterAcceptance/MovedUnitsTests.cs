using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Cluster.OwnedUnits;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.ConfigFlow;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;
using Reeve.Infrastructure.Workloads.Gateway.Observation;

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
        TriggerHostOwnedUnit.Key,
        MatterBridgeLinkOwnedUnit.Key,
        ConfigFlowReconciliationJob.Key,
        PluginGrantRestoreJob.Key,
        TrustedKeysRevalidationJob.Key,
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
