using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Xunit;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class PooledInstanceMoveAcrossPoolsTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private const string Resource = "bridge-1";

    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose() => AcceptanceIdentity.Set(defaultUserId);

    [Fact]
    public async Task A_type_moved_to_another_pool_starts_its_instance_there_only_after_the_pool_it_left_has_stopped_the_copy_and_ended_its_lease()
    {
        var rig = await PoolHostArrangement.StartAsync(factory, "pooled-move-lease");
        Exception? failure = null;
        try
        {
            var from = await rig.CreatePoolAsync();
            var to = await rig.CreatePoolAsync();
            await rig.InstallAsync();
            await rig.AssignAsync(rig.B, from);
            await rig.WaitAssignedEverywhereAsync(from);
            var gate = Path.Combine(Path.GetDirectoryName(rig.Probe.Path)!, $"stop-{Guid.NewGuid():N}.gate");
            var instanceId = await rig.CreateInstanceAsync(
                enabled: true,
                PoolHostArrangement.PluginTypeId,
                new Dictionary<string, string> { ["hold-lease"] = Resource, ["stop"] = "block:" + gate });
            await PoolHostArrangement.WaitRunningAsync(rig.B.Services, instanceId);
            await rig.Probe.WaitForLineAsync("lease-held");

            await rig.AssignAsync(rig.B, to);
            await rig.WaitAssignedEverywhereAsync(to);
            await rig.Probe.WaitForLineAsync("stopping");
            foreach (var replica in new[] { rig.B, rig.C })
            {
                var head = replica.Services.GetRequiredService<Reeve.Application.Generations.IConfigView<PluginConfig>>().Current.Number;
                await PoolHostArrangement.Within(
                    replica.Services.GetRequiredService<PooledProxies>().WhenObservedAtAsync(to.Id, head, CancellationToken.None),
                    PoolHostBounds.Settled,
                    $"replica {replica.ReplicaId} sent the pool the type moved to its set of generation {head}");
                replica.Services.GetRequiredService<PooledProxies>().PoolOf(instanceId).Should().Be(from.Id, "the copy in the pool the type left still holds the lease");
            }

            rig.Probe.Lines().Count(line => line == "lease-held").Should().Be(1, "no second copy took the lease while the first one was stopping");

            await File.WriteAllTextAsync(gate, string.Empty);
            await rig.Probe.WaitForLineAsync("lease-held", 2);
            var lines = rig.Probe.Lines().Where(line => line.StartsWith("lease-", StringComparison.Ordinal)).ToList();
            lines.Should().Equal("lease-held", "lease-lost", "lease-held");
            await Waits.UntilAsync(
                () => rig.B.Services.GetRequiredService<PooledProxies>().PoolOf(instanceId) == to.Id,
                "the instance runs in the pool the type moved to",
                PoolHostBounds.Settled);
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            await rig.FinishAsync(failure);
        }
    }
}
