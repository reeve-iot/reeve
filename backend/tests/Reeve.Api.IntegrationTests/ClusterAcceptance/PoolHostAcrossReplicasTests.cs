using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginHost.Protocol;
using Microsoft.Extensions.DependencyInjection;

using SourceHealth = Reeve.Domain.Entities.SourceHealth;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class PoolHostAcrossReplicasTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose() => AcceptanceIdentity.Set(defaultUserId);

    [Fact]
    public async Task A_pool_process_dialing_one_replica_is_admitted_there_and_another_replica_names_that_replica_as_the_host()
    {
        await RunAsync("pool-host-admission", async rig =>
        {
            var pool = await rig.CreatePoolAsync();
            var process = rig.StartProcess(rig.BridgeB, pool);

            await rig.WaitAdmittedAsync(rig.B, process, pool, PoolHostBounds.Admission);
            await Waits.UntilAsync(
                async () => (await rig.PoolOfAsync(rig.C, pool.Id)).HostReplicaId == rig.B.ReplicaId,
                $"the pool list of replica {rig.C.ReplicaId} names replica {rig.B.ReplicaId} as the host",
                PoolHostBounds.StatusView(rig.C.Services));

            var atC = await rig.PoolOfAsync(rig.C, pool.Id);
            atC.Connected.Should().BeTrue("the host's session counts as the pool's session on every replica");
            (await rig.PoolOfAsync(rig.B, pool.Id)).HostReplicaId.Should().Be(rig.B.ReplicaId);
            rig.C.Services.GetRequiredService<IPoolReplicas>().TryGetLocal(pool.Id).Should().BeNull("only the host holds the session");
        });
    }

    [Fact]
    public async Task A_second_process_dialing_another_replica_is_refused_as_hosted_elsewhere_while_the_first_lives()
    {
        await RunAsync("pool-host-refusal", async rig =>
        {
            var pool = await rig.CreatePoolAsync();
            var first = rig.StartProcess(rig.BridgeB, pool);
            await rig.WaitAdmittedAsync(rig.B, first, pool, PoolHostBounds.Admission);
            var second = rig.StartProcess(rig.BridgeC, pool);

            await second.WaitForErrorAsync("pool_hosted_elsewhere", bound: PoolHostBounds.Admission);
            await second.WaitForErrorAsync("pool_hosted_elsewhere", count: 2, bound: PoolHostBounds.Admission);
            var refusedText = second.ErrorText;
            var stillRetrying = !second.HasExited;
            await second.DisposeAsync();

            refusedText.Contains(pool.Token, StringComparison.Ordinal).Should().BeFalse("the refused process writes no token");
            stillRetrying.Should().BeTrue("a refused pool keeps retrying");
            rig.C.Services.GetRequiredService<IPoolReplicas>().TryGetLocal(pool.Id).Should().BeNull();
            rig.B.Services.GetRequiredService<IPoolReplicas>().TryGetLocal(pool.Id).Should().NotBeNull();
            first.HasExited.Should().BeFalse("the refusal leaves the host's session alone");
        });
    }

    [Fact]
    public async Task A_token_rotated_at_one_replica_closes_the_session_at_the_host()
    {
        await RunAsync("pool-host-rotate", async rig =>
        {
            var pool = await rig.CreatePoolAsync();
            var process = rig.StartProcess(rig.BridgeB, pool);
            await rig.WaitAdmittedAsync(rig.B, process, pool, PoolHostBounds.Admission);

            using var rotation = await PoolHostArrangement.Within(
                rig.C.Client.PostAsync($"/api/plugins/pools/{pool.Id}/token", null),
                PoolHostBounds.Rest,
                "the token is rotated");

            rotation.StatusCode.Should().Be(HttpStatusCode.NoContent, await rotation.Content.ReadAsStringAsync());
            await process.WaitForErrorAsync($"shut down: {PluginPoolService.TokenRotatedCloseReason}", bound: PoolHostBounds.Convergence);
            (await PoolHostArrangement.Within(process.ExitCodeAsync(), PoolDeadlines.SessionEndExit, "the pool process whose token was rotated ends")).Should().Be(0);
        });
    }

    private async Task RunAsync(string name, Func<PoolHostArrangement, Task> history)
    {
        var rig = await PoolHostArrangement.StartAsync(factory, name);
        Exception? failure = null;
        try
        {
            await history(rig);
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
