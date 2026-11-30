using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Application.Abstractions;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Infrastructure.Cluster;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
[Trait("History", "Ask")]
public sealed partial class AskTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private const string Marker = "ask-marker-3f9c07";
    private static readonly TimeSpan ServingBound = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan SubmitBound = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan LeaseBound = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan ReadmissionBound = TimeSpan.FromMinutes(3);

    private readonly HttpClient onA = factory.CreateClient();
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose()
    {
        AcceptanceIdentity.Set(defaultUserId);
        onA.Dispose();
    }

    [Fact]
    public async Task a_submit_on_a_peer_runs_on_the_owner_sealed_and_once_the_killed_owners_lease_expires_the_peer_adopts_it()
    {
        var (b, _) = await PrepareAsync("ask-killed");
        FencedReplica? owner = null;
        HeldFlowPlugin? plugin = null;
        Exception? failure = null;
        try
        {
            owner = await factory.StartReplicaAsync("ask-killed", linkRedis: true);
            plugin = HeldFlowPlugin.RegisterOnEvery(factory.Hosts, secret: true);
            var flowId = await plugin.StartAsync(owner.Client);

            string traffic;
            await using (var monitor = await RedisMonitor.StartAsync(factory.RedisConnectionString))
            {
                using var relayed = await HeldFlowPlugin.SubmitAsync(b.Client, flowId, Marker);
                var reply = await relayed.Content.ReadAsStringAsync();
                relayed.StatusCode.Should().Be(HttpStatusCode.OK, reply);
                reply.Should().Contain(HeldFlowPlugin.AnswerMarker, "the owner's answer carries a marker of its own");
                traffic = await monitor.StopAsync();
            }

            plugin.Log.SubmitsOf(flowId).Should().Equal([owner.ReplicaId], "a submit landing on B runs on the flow's owner");
            plugin.Log.SecretsOf(flowId).Should().Equal([Marker], "the owner was given the answer as it was submitted");
            traffic.Should().NotContain(Marker, "the request carries the secret sealed, and the owner stores it encrypted");
            var ask = traffic.Split('\n').Where(line => AskKey().IsMatch(line)).ToArray();
            ask.Should().Contain(line => line.Contains("ask:q:", StringComparison.Ordinal), "the tap saw the request published");
            ask.Should().Contain(line => line.Contains("ask:c:", StringComparison.Ordinal), "the tap saw the ask's record");
            ask.Should().NotContain(line => line.Contains(HeldFlowPlugin.AnswerMarker, StringComparison.Ordinal), "the answer travels sealed");

            factory.Kill(owner.Services);
            factory.CutRedis(owner.Services);
            await Waits.UntilAsync(async () => !await IsRunningAsync(b.Services, owner.ReplicaId), "the killed owner's lease expired", LeaseBound);
            using (var adopted = await HeldFlowPlugin.SubmitUntilAnsweredAsync(b.Client, flowId, SubmitBound, Marker))
            {
                adopted.StatusCode.Should().Be(HttpStatusCode.OK, await adopted.Content.ReadAsStringAsync());
            }

            plugin.Log.SubmitsOf(flowId).Should().Equal([owner.ReplicaId, b.ReplicaId], "B adopted the flow and ran the step itself");
            (await HeldFlowPlugin.StoredOwnerAsync(factory.Services, flowId)).Should().Be(HeldFlowPlugin.ProcessOf(b.Services));
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            plugin?.Dispose();
            await EndAsync(failure, owner);
        }
    }

    [Fact]
    public async Task after_its_owner_restarts_under_its_id_a_flow_is_adopted_on_gone_and_the_old_process_step_write_is_refused()
    {
        await PrepareAsync("ask-restarted");
        FencedReplica? before = null;
        FencedReplica? after = null;
        HeldFlowPlugin? plugin = null;
        HeldFlowPlugin.SubmitHold? hold = null;
        Exception? failure = null;
        try
        {
            before = await factory.StartReplicaAsync(
                "ask-restarted", settings: new Dictionary<string, string> { ["ConfigFlow:PollingSubmitTimeoutMs"] = "600000" });
            plugin = HeldFlowPlugin.RegisterOnEvery(factory.Hosts);
            var stale = HeldFlowPlugin.ProcessOf(before.Services);
            var adoptedByA = await plugin.StartAsync(before.Client);
            var adoptedBySuccessor = await plugin.StartAsync(before.Client);

            hold = plugin.HoldNextOn(before.ReplicaId);
            using var staleClient = before.CreateUnboundedClient();
            var staleSubmit = HeldFlowPlugin.SubmitAsync(staleClient, adoptedByA);
            await hold.Entered.WaitAsync(SubmitBound);
            var requestWait = before.Services.GetRequiredService<IOptions<ClusterOptions>>().Value.ProxyReadTimeout!.Value;
            await before.DrainAsync(CancellationToken.None).WaitAsync(requestWait + SubmitBound);

            after = await factory.StartReplicaAsync("ask-restarted", replicaId: before.ReplicaId);
            plugin.RegisterOn(after.Services);
            var successor = HeldFlowPlugin.ProcessOf(after.Services);
            (await IsRunningAsync(factory.Services, before.ReplicaId)).Should().BeTrue(
                "the replica id runs again, so only its new process can say the old one is gone");

            using (var onGone = await HeldFlowPlugin.SubmitUntilAnsweredAsync(onA, adoptedByA, SubmitBound))
            {
                onGone.StatusCode.Should().Be(HttpStatusCode.OK, await onGone.Content.ReadAsStringAsync());
            }

            plugin.Log.ProcessesOf(adoptedByA).Should().Equal([stale, HeldFlowPlugin.ProcessOf(factory.Services)], "A adopted on gone");
            (await HeldFlowPlugin.StoredOwnerAsync(factory.Services, adoptedByA)).Should().Be(HeldFlowPlugin.ProcessOf(factory.Services));

            using (var onSuccessor = await HeldFlowPlugin.SubmitUntilAnsweredAsync(after.Client, adoptedBySuccessor, SubmitBound))
            {
                onSuccessor.StatusCode.Should().Be(HttpStatusCode.OK, await onSuccessor.Content.ReadAsStringAsync());
            }

            plugin.Log.ProcessesOf(adoptedBySuccessor).Should().Equal([successor], "the new process adopts its predecessor's flow without asking");
            (await HeldFlowPlugin.StoredOwnerAsync(factory.Services, adoptedBySuccessor)).Should().Be(successor);

            hold.Release(new ConfigFlowResult.Poll(HeldFlowPlugin.StepId, 100));
            using (var refused = await staleSubmit.WaitAsync(SubmitBound))
            {
                refused.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, await refused.Content.ReadAsStringAsync());
                (await AcceptanceSupport.ErrorCodeAsync(refused)).Should().Be(
                    ConfigFlowErrorCodes.FlowOwnerBusy, "the old process's step write is conditioned on it still being the stored owner");
            }

            (await HeldFlowPlugin.StoredOwnerAsync(factory.Services, adoptedByA)).Should().Be(
                HeldFlowPlugin.ProcessOf(factory.Services), "the refused step write changed nothing");
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            hold?.Release(new ConfigFlowResult.Poll(HeldFlowPlugin.StepId, 100));
            plugin?.Dispose();
            await EndAsync(failure, before, after);
        }
    }

    [Fact]
    public async Task while_its_owner_stops_a_flow_answers_owner_busy_and_once_the_owner_has_stopped_it_is_adopted()
    {
        var (b, _) = await PrepareAsync("ask-stopped");
        FencedReplica? owner = null;
        IServiceProvider? ownerHost = null;
        HeldFlowPlugin? plugin = null;
        HeldFlowPlugin.SubmitHold? hold = null;
        Task? stop = null;
        Exception? failure = null;
        try
        {
            owner = await factory.StartReplicaAsync("ask-stopped");
            ownerHost = owner.Services;
            plugin = HeldFlowPlugin.RegisterOnEvery(factory.Hosts);
            var ownerProcess = HeldFlowPlugin.ProcessOf(owner.Services);
            var flowId = await plugin.StartAsync(owner.Client);

            hold = plugin.HoldNextOn(owner.ReplicaId);
            var relayed = HeldFlowPlugin.SubmitAsync(b.Client, flowId);
            await hold.Entered.WaitAsync(SubmitBound);
            var onOwner = ownerHost.GetRequiredService<IReplicaRequestRelay>();
            stop = factory.StopReplicaAsync(owner);
            await Waits.UntilAsync(() => onOwner.IsStopping, "the owner's stop reached its dispatcher", SubmitBound);

            using (var busy = await HeldFlowPlugin.SubmitAsync(onA, flowId))
            {
                busy.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, await busy.Content.ReadAsStringAsync());
                (await AcceptanceSupport.ErrorCodeAsync(busy)).Should().Be(ConfigFlowErrorCodes.FlowOwnerBusy, "a stopping owner takes no new step");
            }

            (await AcceptanceSupport.MemberStateAsync(factory, owner.ReplicaId)).Should().NotBe(
                "draining", "the owner's row is written draining only after the step it took has finished");
            (await HeldFlowPlugin.StoredOwnerAsync(factory.Services, flowId)).Should().Be(ownerProcess, "nobody adopts a stopping owner's flow");

            hold.Release(new ConfigFlowResult.Poll(HeldFlowPlugin.StepId, 100));
            using (var finished = await relayed.WaitAsync(SubmitBound))
            {
                finished.StatusCode.Should().Be(HttpStatusCode.OK, await finished.Content.ReadAsStringAsync());
            }

            await stop.WaitAsync(ServingBound);
            (await AcceptanceSupport.MemberStateAsync(factory, owner.ReplicaId)).Should().Be("draining");
            using (var adopted = await HeldFlowPlugin.SubmitUntilAnsweredAsync(onA, flowId, SubmitBound))
            {
                adopted.StatusCode.Should().Be(HttpStatusCode.OK, await adopted.Content.ReadAsStringAsync());
            }

            plugin.Log.SubmitsOf(flowId).Should().Equal([owner.ReplicaId, FenceSteps.ReplicaIdOf(factory.Services)], "A adopted the stopped owner's flow");
            (await HeldFlowPlugin.StoredOwnerAsync(factory.Services, flowId)).Should().Be(HeldFlowPlugin.ProcessOf(factory.Services));
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            hold?.Release(new ConfigFlowResult.Poll(HeldFlowPlugin.StepId, 100));
            if (stop is null)
            {
                plugin?.Dispose();
                await EndAsync(failure, owner);
            }
            else
            {
                await EndAfterStopAsync(failure, stop, () =>
                {
                    plugin?.Forget(ownerHost!);
                    plugin?.Dispose();
                });
            }
        }
    }

    [Fact]
    public async Task an_owner_cut_off_redis_is_not_reached_so_a_submit_answers_owner_busy_without_adopting_and_a_restart_answers_503()
    {
        await PrepareAsync("ask-redis-cut");
        FencedReplica? owner = null;
        FencedReplica? sender = null;
        HeldFlowPlugin? plugin = null;
        Exception? failure = null;
        try
        {
            owner = await factory.StartReplicaAsync("ask-redis-cut", linkRedis: true);
            sender = await factory.StartReplicaAsync("ask-redis-sender", linkRedis: true);
            plugin = HeldFlowPlugin.RegisterOnEvery(factory.Hosts);
            var ownerProcess = HeldFlowPlugin.ProcessOf(owner.Services);
            var flowId = await plugin.StartAsync(owner.Client);
            using (var reached = await HeldFlowPlugin.SubmitAsync(sender.Client, flowId))
            {
                reached.StatusCode.Should().Be(HttpStatusCode.OK, await reached.Content.ReadAsStringAsync());
            }

            factory.CutRedis(owner.Services);
            using (var notTaken = await HeldFlowPlugin.SubmitAsync(sender.Client, flowId))
            {
                notTaken.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, await notTaken.Content.ReadAsStringAsync());
                (await AcceptanceSupport.ErrorCodeAsync(notTaken)).Should().Be(ConfigFlowErrorCodes.FlowOwnerBusy);
            }

            (await IsRunningAsync(sender.Services, owner.ReplicaId)).Should().BeTrue("only Redis was cut");
            (await HeldFlowPlugin.StoredOwnerAsync(factory.Services, flowId)).Should().Be(ownerProcess, "an owner that was not reached is not adopted from");
            plugin.Log.SubmitsOf(flowId).Should().Equal([owner.ReplicaId], "no step ran anywhere while the owner was cut off");

            using (var restart = await RestartAsync(sender.Client, owner.ReplicaId))
            {
                restart.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, await restart.Content.ReadAsStringAsync());
                (await AcceptanceSupport.ErrorCodeAsync(restart)).Should().Be(RecoveryErrorCodes.ReplicaUnreachable, "the owner never took it");
            }

            factory.RestoreRedis(owner.Services);
            factory.CutRedis(sender.Services);
            using (var neverSent = await RestartAsync(sender.Client, owner.ReplicaId))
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
            plugin?.Dispose();
            await EndAsync(failure, owner, sender);
        }
    }

    [Fact]
    public async Task a_fenced_owner_is_asked_answers_owner_busy_keeps_its_flow_and_continues_it_once_readmitted()
    {
        await PrepareAsync("ask-fenced");
        FencedReplica? owner = null;
        HeldFlowPlugin? plugin = null;
        Exception? failure = null;
        try
        {
            owner = await factory.StartReplicaAsync("ask-fenced");
            plugin = HeldFlowPlugin.RegisterOnEvery(factory.Hosts);
            var ownerProcess = HeldFlowPlugin.ProcessOf(owner.Services);
            var flowId = await plugin.StartAsync(owner.Client);
            using (var first = await HeldFlowPlugin.SubmitUntilAnsweredAsync(onA, flowId, SubmitBound))
            {
                first.StatusCode.Should().Be(HttpStatusCode.OK, await first.Content.ReadAsStringAsync());
            }

            await factory.StallFenceAsync(owner.Services);
            await Waits.UntilAsync(
                async () => await AcceptanceSupport.MemberStateAsync(factory, owner.ReplicaId) == "fenced", "the owner's row reads fenced", SubmitBound);
            (await IsRunningAsync(factory.Services, owner.ReplicaId)).Should().BeTrue("a fenced replica's process lives and is readmitted");
            using (var relayed = await HeldFlowPlugin.SubmitAsync(onA, flowId))
            {
                relayed.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, await relayed.Content.ReadAsStringAsync());
                (await AcceptanceSupport.ErrorCodeAsync(relayed)).Should().Be(ConfigFlowErrorCodes.FlowOwnerBusy, "the fenced owner takes no step");
            }

            (await AcceptanceSupport.MemberStateAsync(factory, owner.ReplicaId)).Should().Be(
                "fenced", "the row still reads fenced, so the submit's roster read saw it so");
            plugin.Log.SubmitsOf(flowId).Should().HaveCount(1, "no step ran while the owner was fenced");
            (await HeldFlowPlugin.StoredOwnerAsync(factory.Services, flowId)).Should().Be(ownerProcess, "nobody adopts a fenced owner's flow");

            ClusterAcceptanceFactory.FaultsOf(owner.Services).ClearAll();
            await ReplicaPhases.WaitForPhaseAsync(owner.Services, ReplicaPhase.Serving, ReadmissionBound);
            using (var after = await HeldFlowPlugin.SubmitUntilAnsweredAsync(onA, flowId, SubmitBound))
            {
                after.StatusCode.Should().Be(HttpStatusCode.OK, await after.Content.ReadAsStringAsync());
            }

            plugin.Log.ProcessesOf(flowId).Should().Equal([ownerProcess, ownerProcess], "the readmitted process continues its own flow");
            (await HeldFlowPlugin.StoredOwnerAsync(factory.Services, flowId)).Should().Be(ownerProcess);
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            plugin?.Dispose();
            await EndAsync(failure, owner);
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

    private static async Task<bool> IsRunningAsync(IServiceProvider host, string replicaId) =>
        ReplicaRunning.IsRunning(await host.GetRequiredService<IClusterStatus>().ReadAsync(CancellationToken.None), replicaId);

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

    private async Task EndAfterStopAsync(Exception? failure, Task stop, Action afterStop)
    {
        try
        {
            await stop;
            afterStop();
        }
        catch (Exception stopFailure) when (failure is not null)
        {
            throw new AggregateException("A replica did not stop after the history failed.", failure, stopFailure);
        }
        finally
        {
            await factory.RestoreFleetAsync(failure);
        }
    }

    [GeneratedRegex(@"(?<![A-Za-z])ask:[cqr]:")]
    private static partial Regex AskKey();
}
