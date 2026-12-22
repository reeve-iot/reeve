using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Contracts;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
[Trait("History", "Ask")]
public sealed class AskTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private static readonly TimeSpan ServingBound = TimeSpan.FromSeconds(60);
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose()
    {
        AcceptanceIdentity.Set(defaultUserId);
    }

    [Fact]
    public async Task a_restart_of_a_replica_cut_off_redis_and_one_a_cut_off_sender_asks_for_both_answer_503()
    {
        await PrepareAsync("ask-redis-cut");
        FencedReplica? target = null;
        FencedReplica? sender = null;
        Exception? failure = null;
        try
        {
            target = await factory.StartReplicaAsync("ask-redis-cut", linkRedis: true);
            sender = await factory.StartReplicaAsync("ask-redis-sender", linkRedis: true);
            factory.CutRedis(target.Services);
            using (var restart = await RestartAsync(sender.Client, target.ReplicaId))
            {
                restart.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, await restart.Content.ReadAsStringAsync());
                (await AcceptanceSupport.ErrorCodeAsync(restart)).Should().Be(RecoveryErrorCodes.ReplicaUnreachable, "the target never took it");
            }

            factory.RestoreRedis(target.Services);
            factory.CutRedis(sender.Services);
            using (var neverSent = await RestartAsync(sender.Client, target.ReplicaId))
            {
                neverSent.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, await neverSent.Content.ReadAsStringAsync());
                (await AcceptanceSupport.ErrorCodeAsync(neverSent)).Should().Be(RecoveryErrorCodes.ReplicaUnreachable, "the sender sent nothing");
            }
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            await EndAsync(failure, target, sender);
        }
    }

    private async Task<(FencedReplica B, FencedReplica C)> PrepareAsync(string history)
    {
        await factory.ResetDatabaseAsync();
        var peers = await factory.PeersAsync();
        await factory.AssertAllServingAsync(ServingBound);
        await AcceptanceSupport.AdministratorAsync(factory, history);
        return peers;
    }

    private static Task<HttpResponseMessage> RestartAsync(HttpClient client, string replicaId) =>
        client.PostAsJsonAsync("/api/admin/recovery/restart", new RestartConfirmRequest(true, replicaId));

    private async Task EndAsync(Exception? failure, params FencedReplica?[] replicas)
    {
        var stopFailures = new List<Exception>();
        foreach (var replica in replicas.OfType<FencedReplica>())
        {
            try
            {
                factory.Reconnect(replica.Services);
                await factory.StopReplicaAsync(replica);
            }
            catch (Exception stopFailure)
            {
                stopFailures.Add(stopFailure);
            }
        }

        try
        {
            if (stopFailures.Count > 0)
            {
                throw new AggregateException("A replica of the history did not stop.", failure is null ? stopFailures : [failure, .. stopFailures]);
            }
        }
        finally
        {
            await factory.RestoreFleetAsync(failure);
        }
    }
}
