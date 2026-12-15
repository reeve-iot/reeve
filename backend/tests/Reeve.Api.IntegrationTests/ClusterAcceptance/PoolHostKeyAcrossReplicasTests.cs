using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Abstractions;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Infrastructure.Plugins.Pools.External;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class PoolHostKeyAcrossReplicasTests(ClusterAcceptanceFactory factory)
{
    private const string Probe = "test.pool-host-key";

    private static readonly TimeSpan Answer = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task A_request_for_a_pool_s_host_key_reaches_the_replica_that_holds_the_pool_s_session()
    {
        await RunAsync("pool-host-key", async rig =>
        {
            var pool = await rig.CreatePoolAsync();
            var process = rig.StartProcess(rig.BridgeB, pool);
            await rig.WaitAdmittedAsync(rig.B, process, pool, PoolHostBounds.Admission);
            using var atB = Answering(rig.B);
            using var atC = Answering(rig.C);

            var outcome = await RelayOf(rig.C).SendToOwnerAsync(PoolHostUnit.Kind, pool.Id, Probe, "hello", PoolHostBounds.Admission, CancellationToken.None);

            outcome.Should().Be(new ReplicaRelayOutcome.Answered(rig.B.ReplicaId));
        });
    }

    [Fact]
    public async Task A_pool_that_moves_to_another_replica_takes_its_host_key_with_it()
    {
        await RunAsync("pool-host-key-move", async rig =>
        {
            var pool = await rig.CreatePoolAsync();
            var first = rig.StartProcess(rig.BridgeB, pool);
            await rig.WaitAdmittedAsync(rig.B, first, pool, PoolHostBounds.Admission);
            using var atB = Answering(rig.B);
            using var atC = Answering(rig.C);
            await Waits.UntilAsync(
                async () => await AskAsync(rig.C, pool.Id) == new ReplicaRelayOutcome.Answered(rig.B.ReplicaId),
                $"replica {rig.B.ReplicaId} answers for the pool's host key",
                PoolHostBounds.Admission);

            await first.DisposeAsync();
            await Waits.UntilAsync(
                async () => await AskAsync(rig.C, pool.Id) is ReplicaRelayOutcome.NotTaken,
                "the host key ends with the pool's session, so nobody answers for it",
                PoolHostBounds.HostStop);
            var second = rig.StartProcess(rig.BridgeC, pool);
            await rig.WaitAdmittedAsync(rig.C, second, pool, PoolHostBounds.AdmissionAfterLoss(rig.C.Services));

            var outcome = await RelayOf(rig.B).SendToOwnerAsync(PoolHostUnit.Kind, pool.Id, Probe, "hello", PoolHostBounds.Admission, CancellationToken.None);

            outcome.Should().Be(new ReplicaRelayOutcome.Answered(rig.C.ReplicaId));
        });
    }

    private static IReplicaRequestRelay RelayOf(FencedReplica replica) => replica.Services.GetRequiredService<IReplicaRequestRelay>();

    private static IDisposable Answering(FencedReplica replica) =>
        RelayOf(replica).Handle(Probe, (_, _) => Task.FromResult(replica.ReplicaId));

    private static Task<ReplicaRelayOutcome> AskAsync(FencedReplica from, string poolId) =>
        RelayOf(from).SendToOwnerAsync(PoolHostUnit.Kind, poolId, Probe, "hello", Answer, CancellationToken.None);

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
