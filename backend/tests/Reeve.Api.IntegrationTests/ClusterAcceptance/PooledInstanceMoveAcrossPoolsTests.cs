using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Supervision;
using Reeve.PluginHost.Protocol.Plugins;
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
            await rig.WaitConnectedAtFactoryHostAsync();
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
                var applied = await replica.Services.GetRequiredService<IPoolApplies>().ApplyAsync(to.Id, CancellationToken.None);
                applied.Should().BeOfType<PoolApplied.Observed>().Which.Held.Should().Equal(instanceId);
                await Waits.UntilAsync(
                    () => replica.Services.GetRequiredService<PooledProxies>().PoolOf(instanceId) == from.Id,
                    $"replica {replica.ReplicaId} sees the copy in the pool the type left",
                    PoolHostBounds.Settled);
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

    [Fact]
    public async Task A_pool_that_returns_after_its_type_was_moved_away_cannot_start_the_instance_it_stored_as_wanted()
    {
        var rig = await PoolHostArrangement.StartAsync(factory, "pooled-move-return");
        Exception? failure = null;
        try
        {
            var from = await rig.CreatePoolAsync();
            var to = await rig.CreatePoolAsync();
            await rig.InstallAsync();
            await rig.AssignAsync(rig.B, from);
            await rig.WaitAssignedEverywhereAsync(from);
            var instanceId = await rig.CreateInstanceAsync(enabled: true);
            await PoolHostArrangement.WaitRunningAsync(rig.B.Services, instanceId);
            var build = PoolHostArrangement.RunningOf(rig.B.Services, instanceId)!.LoadedBuild;

            await rig.DisposeSiloAsync(from);
            await rig.AssignAsync(rig.B, to);
            await rig.WaitAssignedEverywhereAsync(to);
            await Waits.UntilAsync(
                async () =>
                {
                    await RaiseLostEverywhereAsync(rig, from);
                    await rig.B.Services.GetRequiredService<IPoolApplies>().ApplyAsync(to.Id, CancellationToken.None);
                    return rig.Probe.Lines().Count(line => line == "starting") == 2;
                },
                "the instance starts in the pool the type moved to while the pool it left is lost",
                PoolHostBounds.Settled);

            await rig.ReturnSiloAsync(from);
            var returned = rig.B.Services.GetRequiredService<IPoolClientRoster>().Connected().Single(pool => pool.PoolId == from.Id);
            var grain = returned.Client.GetGrain<IPluginInstanceGrain>(instanceId);
            InstanceState answer = new InstanceState.Stopped();
            await Waits.UntilAsync(
                async () =>
                {
                    answer = await grain.Start(build);
                    return answer is not InstanceState.Failed { Fault: var fault }
                        || fault.Code == InstanceFaults.NotStartable
                        || fault.Message.Contains(PluginFilesCodes.NotOffered, StringComparison.Ordinal);
                },
                "a backend replica answers the start of the pool that returned",
                PoolHostBounds.Settled);

            answer.Should().BeOfType<InstanceState.Failed>("the backend serves an instance only to the pool its type is assigned to");
            rig.Probe.Lines().Count(line => line == "starting").Should().Be(2, "the pool that returned ran no plugin code of the instance");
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

    private static async Task RaiseLostEverywhereAsync(PoolHostArrangement rig, PoolHostArrangement.HostedPool pool)
    {
        await using var scope = rig.B.Services.CreateAsyncScope();
        var kind = AlertKindCatalog.All["plugin.pool_not_connected"];
        await scope.ServiceProvider.GetRequiredService<IAlertRegistry>().RaiseAsync(new AlertRaiseRequest(
            AlertFingerprint.Create(kind, new Dictionary<string, string?> { ["poolId"] = pool.Id }),
            IssueSeverity.Error,
            new AlertPayload("The pool is lost everywhere.", null, null, null, $$"""{"replicas":[],"poolId":"{{pool.Id}}","lostEverywhere":true}"""),
            scope.ServiceProvider.GetRequiredService<ISystemClock>().UtcNow));
    }
}
