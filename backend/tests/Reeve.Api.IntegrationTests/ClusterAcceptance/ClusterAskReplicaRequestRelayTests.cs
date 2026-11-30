using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Cluster.Ask;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
[Trait("History", "RelayOverAsk")]
public sealed class ClusterAskReplicaRequestRelayTests(ClusterAcceptanceFactory factory)
{
    private const string Echo = "test.relay.echo";
    private const string Hold = "test.relay.hold";
    private const string Marker = "relay-marker-5d2e81";
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ServingBound = TimeSpan.FromSeconds(60);

    private IReplicaRequestRelay OnA => factory.Services.GetRequiredService<IReplicaRequestRelay>();

    [Fact]
    public async Task A_running_peer_answers_a_process_or_replica_addressed_send_and_nothing_of_it_is_readable_in_redis()
    {
        var (b, _) = await factory.PeersAsync();
        await factory.AssertAllServingAsync(ServingBound);
        var onB = b.Services.GetRequiredService<IReplicaRequestRelay>();
        using var echo = onB.Handle(Echo, (body, _) => Task.FromResult(body + "|" + Marker + "-reply"));

        string traffic;
        ReplicaRelayOutcome outcome;
        await using (var monitor = await RedisMonitor.StartAsync(factory.RedisConnectionString))
        {
            outcome = await OnA.SendAsync(onB.Local, Echo, Marker, Budget, CancellationToken.None);
            traffic = await monitor.StopAsync();
        }

        outcome.Should().Be(new ReplicaRelayOutcome.Answered(Marker + "|" + Marker + "-reply"));
        traffic.Should().Contain("PUBLISH", "the tap saw the ask's traffic").And.NotContain(Marker).And.NotContain(Echo);
        (await OnA.SendToReplicaAsync(b.ReplicaId, Echo, "x", Budget, CancellationToken.None))
            .Should().Be(new ReplicaRelayOutcome.Answered("x|" + Marker + "-reply"));
    }

    [Fact]
    public async Task A_send_for_an_earlier_process_of_a_running_peer_is_answered_gone()
    {
        var (b, _) = await factory.PeersAsync();
        await factory.AssertAllServingAsync(ServingBound);
        using var echo = b.Services.GetRequiredService<IReplicaRequestRelay>().Handle(Echo, (body, _) => Task.FromResult(body));

        (await OnA.SendAsync(new ReplicaProcess(b.ReplicaId, Guid.NewGuid()), Echo, "x", Budget, CancellationToken.None))
            .Should().BeOfType<ReplicaRelayOutcome.TargetGone>();
    }

    [Fact]
    public async Task A_handler_past_its_budget_is_no_answer_and_a_type_with_no_handler_is_not_taken()
    {
        var (b, _) = await factory.PeersAsync();
        await factory.AssertAllServingAsync(ServingBound);
        var onB = b.Services.GetRequiredService<IReplicaRequestRelay>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var hold = onB.Handle(Hold, async (body, _) => { await release.Task; return body; });
        try
        {
            (await OnA.SendAsync(onB.Local, Hold, "x", TimeSpan.FromSeconds(1), CancellationToken.None))
                .Should().BeOfType<ReplicaRelayOutcome.NoAnswer>();
        }
        finally
        {
            release.TrySetResult();
        }

        (await OnA.SendAsync(onB.Local, "test.relay.unregistered", "x", Budget, CancellationToken.None))
            .Should().BeOfType<ReplicaRelayOutcome.NotTaken>();
    }

    [Fact]
    public async Task A_stopping_peer_is_busy_and_once_drained_it_is_gone_to_its_process_and_not_taken_to_its_replica()
    {
        await factory.PeersAsync();
        FencedReplica? stopping = null;
        Exception? failure = null;
        try
        {
            stopping = await factory.StartReplicaAsync("relay-stop");
            var onStopping = stopping.Services.GetRequiredService<IReplicaRequestRelay>();
            using var echo = onStopping.Handle(Echo, (body, _) => Task.FromResult(body));
            (await OnA.SendAsync(onStopping.Local, Echo, "x", Budget, CancellationToken.None))
                .Should().Be(new ReplicaRelayOutcome.Answered("x"));

            await stopping.Services.GetRequiredService<ReeveMemberAskDispatcher>().StoppingAsync(CancellationToken.None);
            (await OnA.SendAsync(onStopping.Local, Echo, "x", Budget, CancellationToken.None))
                .Should().BeOfType<ReplicaRelayOutcome.NotTaken>("a stopping process runs no new request, and its flows are not adopted yet");

            await stopping.DrainAsync(CancellationToken.None);
            (await AcceptanceSupport.MemberStateAsync(factory, stopping.ReplicaId)).Should().Be("draining");
            (await OnA.SendAsync(onStopping.Local, Echo, "x", Budget, CancellationToken.None))
                .Should().BeOfType<ReplicaRelayOutcome.TargetGone>("a drained process has exited, so its flows are adopted");
            (await OnA.SendToReplicaAsync(stopping.ReplicaId, Echo, "x", Budget, CancellationToken.None))
                .Should().BeOfType<ReplicaRelayOutcome.NotTaken>();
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
                if (stopping is not null)
                {
                    await factory.StopReplicaAsync(stopping);
                }
            }
            catch (Exception stopFailure) when (failure is not null)
            {
                throw new AggregateException("A replica did not stop after the test failed.", failure, stopFailure);
            }
            finally
            {
                await factory.RestoreFleetAsync(failure);
            }
        }
    }

    [Fact]
    public async Task A_host_stop_finishes_the_requests_its_replica_took_before_peers_read_it_as_drained()
    {
        await factory.PeersAsync();
        FencedReplica? stopping = null;
        Task? stop = null;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? failure = null;
        try
        {
            stopping = await factory.StartReplicaAsync("relay-stop-order");
            var onStopping = stopping.Services.GetRequiredService<IReplicaRequestRelay>();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var hold = onStopping.Handle(Hold, async (body, _) => { entered.TrySetResult(); await release.Task; return body; });
            using var echo = onStopping.Handle(Echo, (body, _) => Task.FromResult(body));
            var held = OnA.SendAsync(onStopping.Local, Hold, "x", Budget, CancellationToken.None);
            await entered.Task.WaitAsync(Budget);

            stop = factory.StopReplicaAsync(stopping);
            await Waits.UntilAsync(() => onStopping.IsStopping, "the host's stop reached the dispatcher", Budget);
            (await AcceptanceSupport.MemberStateAsync(factory, stopping.ReplicaId)).Should().NotBe(
                "draining", "peers adopt on the draining row, and the held request still runs there");
            (await OnA.SendAsync(onStopping.Local, Echo, "x", Budget, CancellationToken.None))
                .Should().BeOfType<ReplicaRelayOutcome.NotTaken>("a stopping process runs no new request, and its flows are not adopted yet");

            release.TrySetResult();
            (await held).Should().Be(new ReplicaRelayOutcome.Answered("x"));
            await stop.WaitAsync(ServingBound);
            (await AcceptanceSupport.MemberStateAsync(factory, stopping.ReplicaId)).Should().Be("draining");
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            release.TrySetResult();
            try
            {
                if (stop is not null)
                    await stop;
                else if (stopping is not null)
                    await factory.StopReplicaAsync(stopping);
            }
            catch (Exception stopFailure) when (failure is not null)
            {
                throw new AggregateException("A replica did not stop after the test failed.", failure, stopFailure);
            }
            finally
            {
                await factory.RestoreFleetAsync(failure);
            }
        }
    }

    [Fact]
    public async Task A_replica_with_another_ask_key_neither_runs_the_fleets_requests_nor_has_its_own_run()
    {
        await factory.PeersAsync();
        await factory.AssertAllServingAsync(ServingBound);
        FencedReplica? stranger = null;
        Exception? failure = null;
        try
        {
            stranger = await factory.StartReplicaAsync("relay-other-key", settings: new Dictionary<string, string>
            {
                ["Cluster:Redis:AskAuthenticationKey"] = "AnotherFleetsAskAuthenticationKeyAtLeast32BytesLong0123",
            });
            var onStranger = stranger.Services.GetRequiredService<IReplicaRequestRelay>();
            var ran = 0;
            using var strangerEcho = onStranger.Handle(Echo, (body, _) => { Interlocked.Increment(ref ran); return Task.FromResult(body); });
            using var echoOnA = OnA.Handle(Echo, (body, _) => { Interlocked.Increment(ref ran); return Task.FromResult(body); });

            (await OnA.SendAsync(onStranger.Local, Echo, "x", Budget, CancellationToken.None))
                .Should().BeOfType<ReplicaRelayOutcome.NotTaken>("a request whose tag does not verify is not taken");
            (await onStranger.SendAsync(OnA.Local, Echo, "x", Budget, CancellationToken.None))
                .Should().BeOfType<ReplicaRelayOutcome.NotTaken>("the fleet ignores a request signed with another key");
            Volatile.Read(ref ran).Should().Be(0);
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
                if (stranger is not null)
                {
                    await factory.StopReplicaAsync(stranger);
                }
            }
            catch (Exception stopFailure) when (failure is not null)
            {
                throw new AggregateException("A replica did not stop after the test failed.", failure, stopFailure);
            }
            finally
            {
                await factory.RestoreFleetAsync(failure);
            }
        }
    }
}
