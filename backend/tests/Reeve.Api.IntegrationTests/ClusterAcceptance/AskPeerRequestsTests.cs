using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Cameras.MediaPlane.Reconciling;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.OwnedUnits;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Integrations.MatterBridge;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
[Trait("History", "Ask")]
public sealed class AskPeerRequestsTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private static readonly TimeSpan ServingBound = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan AnswerBound = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan LeaseBound = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ReadmissionBound = TimeSpan.FromMinutes(3);

    private static readonly IReadOnlyDictionary<string, string> LongRejoinBackoff = new Dictionary<string, string>
    {
        ["Cluster:RejoinBackoff"] = "00:10:00",
    };

    private readonly HttpClient onA = factory.CreateClient();
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose()
    {
        AcceptanceIdentity.Set(defaultUserId);
        onA.Dispose();
    }

    [Fact]
    public async Task a_fenced_and_a_safe_mode_peer_restart_when_asked_and_a_stopped_one_is_not_found_but_removable_while_a_fenced_one_is_not()
    {
        await PrepareAsync("ask-restart");
        FencedReplica? safe = null;
        FencedReplica? fenced = null;
        Exception? failure = null;
        try
        {
            var safeId = $"ask-safe-{Guid.NewGuid():N}";
            var threshold = factory.Services.GetRequiredService<IOptions<BootstrapOptions>>().Value.AutoEngageThreshold;
            await AcceptanceSupport.ScalarAsync<object>(factory,
                """INSERT INTO bootstrap.replica_boot_state ("ReplicaId", "ConsecutiveFailures") VALUES (@id, @n)""", ("id", safeId), ("n", threshold));
            safe = await factory.StartReplicaAsync("ask-safe", StopRecorder.Install, replicaId: safeId);
            safe.Services.GetRequiredService<ISafeModeState>().IsActive.Should().BeTrue("the replica booted past its failure threshold");

            fenced = await factory.StartReplicaAsync("ask-fenced-restart", StopRecorder.Install, LongRejoinBackoff);
            await factory.StallFenceAsync(fenced.Services);
            await Waits.UntilAsync(
                async () => await AcceptanceSupport.MemberStateAsync(factory, fenced.ReplicaId) == "fenced", "the peer's row reads fenced", AnswerBound);
            using (var refused = await RemoveAsync(fenced.ReplicaId))
            {
                refused.StatusCode.Should().Be(HttpStatusCode.Conflict, "a fenced replica's process runs and is readmitted");
            }

            (await BootStreakAsync(fenced.ReplicaId)).Should().NotBeNull("the fenced peer's boot row is still there");

            foreach (var target in new[] { fenced, safe })
            {
                await SetBootStreakAsync(target.ReplicaId, 1);
                using (var restart = await RestartAsync(onA, target.ReplicaId))
                {
                    restart.StatusCode.Should().Be(HttpStatusCode.Accepted, await restart.Content.ReadAsStringAsync());
                }

                (await BootStreakAsync(target.ReplicaId)).Should().Be(0, $"{target.ReplicaId} cleared its own streak");
                StopRecorder.Of(target).Reasons.Should().ContainSingle("the target scheduled its own stop");
            }

            (await AcceptanceSupport.MemberStateAsync(factory, fenced.ReplicaId)).Should().Be("fenced", "the restart reached it while fenced");

            await factory.StopReplicaAsync(safe);
            var stopped = safe.ReplicaId;
            safe = null;
            (await AcceptanceSupport.MemberStateAsync(factory, stopped)).Should().Be("draining", "a stopped replica's row reads draining");
            using (var restart = await RestartAsync(onA, stopped))
            {
                restart.StatusCode.Should().Be(HttpStatusCode.NotFound, await restart.Content.ReadAsStringAsync());
                (await AcceptanceSupport.ErrorCodeAsync(restart)).Should().Be(RecoveryErrorCodes.ReplicaNotRunning);
            }

            using (var logs = await onA.GetAsync($"api/system/replicas/{stopped}/logs"))
            {
                logs.StatusCode.Should().Be(HttpStatusCode.NotFound, await logs.Content.ReadAsStringAsync());
            }

            using (var removal = await RemoveAsync(stopped))
            {
                removal.StatusCode.Should().Be(HttpStatusCode.NoContent, await removal.Content.ReadAsStringAsync());
            }

            (await BootStreakAsync(stopped)).Should().BeNull("its boot row is gone");
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            try
            {
                await EndAsync(failure, safe, fenced);
            }
            finally
            {
                if (fenced is not null)
                {
                    await AcceptanceSupport.ScalarAsync<object>(
                        factory, "DELETE FROM reeve_cluster.member WHERE replica_id = @id", ("id", fenced.ReplicaId));
                }
            }
        }
    }

    [Fact]
    public async Task a_peers_logs_are_read_through_the_ask()
    {
        var (b, _) = await PrepareAsync("ask-logs");
        Exception? failure = null;
        try
        {
            var marker = $"ask-logs-marker-{Guid.NewGuid():N}";
            b.Services.GetRequiredService<ILoggerFactory>().CreateLogger("AskAcceptance").LogWarning("Peer log line {Marker}", marker);

            using var response = await onA.GetAsync($"api/system/replicas/{b.ReplicaId}/logs?count=200");
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            var logs = await response.Content.ReadFromJsonAsync<SystemReplicaLogsResponse>();
            logs!.ReplicaId.Should().Be(b.ReplicaId, "B answered for itself");
            logs.Lines.Should().Contain(line => line.Message.Contains(marker, StringComparison.Ordinal), "the lines are B's own");
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            await factory.RestoreFleetAsync(failure);
        }
    }

    private async Task<(FencedReplica B, Guid Admin)> PrepareAsync(string history)
    {
        await factory.ResetDatabaseAsync();
        var (b, _) = await factory.PeersAsync();
        await factory.AssertAllServingAsync(ServingBound);
        return (b, await AcceptanceSupport.AdministratorAsync(factory, history));
    }

    private sealed class StopRecorder : IRecoveryHostTerminator
    {
        private readonly ConcurrentQueue<string> reasons = new();

        public IReadOnlyList<string> Reasons => [.. reasons];

        public static void Install(IServiceCollection services) => services.AddSingleton<IRecoveryHostTerminator>(new StopRecorder());

        public static StopRecorder Of(FencedReplica replica) => (StopRecorder)replica.Services.GetRequiredService<IRecoveryHostTerminator>();

        public void ScheduleStop(string reason) => reasons.Enqueue(reason);
    }

    private static async Task<bool> IsRunningAsync(IServiceProvider host, string replicaId) =>
        ReplicaRunning.IsRunning(await host.GetRequiredService<IClusterStatus>().ReadAsync(CancellationToken.None), replicaId);

    private static Task<HttpResponseMessage> RestartAsync(HttpClient client, string replicaId) =>
        client.PostAsJsonAsync("/api/admin/recovery/restart", new RestartConfirmRequest(true, replicaId));

    private Task<HttpResponseMessage> RemoveAsync(string replicaId) => onA.DeleteAsync($"api/system/replicas/{replicaId}");

    private Task<int?> BootStreakAsync(string replicaId) => AcceptanceSupport.ScalarAsync<int?>(factory,
        """SELECT "ConsecutiveFailures" FROM bootstrap.replica_boot_state WHERE "ReplicaId" = @id""", ("id", replicaId));

    private Task SetBootStreakAsync(string replicaId, int failures) => AcceptanceSupport.ScalarAsync<object>(factory,
        """UPDATE bootstrap.replica_boot_state SET "ConsecutiveFailures" = @n WHERE "ReplicaId" = @id""", ("id", replicaId), ("n", failures));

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
