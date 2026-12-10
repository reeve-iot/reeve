using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PoolCallsTests
{
    private const string Target = "plugin.health";

    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task A_call_to_a_replica_that_is_not_published_fails_as_session_ended()
    {
        var replicas = new PublishedReplicas();
        var calls = new PoolCalls(() => replicas, TestPoolLaunches.Child());

        var call = () => CallAsync(calls, PoolReplicaId.New());

        var failure = await call.Should().ThrowAsync<PoolCallException>();
        failure.Which.Code.Should().Be(PoolCallCodes.SessionEnded);
    }

    [Fact]
    public async Task Building_the_caller_does_not_resolve_the_replicas()
    {
        var resolved = 0;
        var replicas = new PublishedReplicas();
        var calls = new PoolCalls(() =>
        {
            Interlocked.Increment(ref resolved);
            return replicas;
        }, TestPoolLaunches.Child());

        resolved.Should().Be(0);
        var replica = replicas.Publish(new CountingCaller());
        await CallAsync(calls, replica.ReplicaId).WaitAsync(HangGuard);

        resolved.Should().Be(1);
    }

    [Fact]
    public async Task A_call_reaches_the_replica_published_after_the_caller_was_built()
    {
        var replicas = new PublishedReplicas();
        var calls = new PoolCalls(() => replicas, TestPoolLaunches.Child());
        var caller = new CountingCaller();
        var replica = replicas.Publish(caller);

        await CallAsync(calls, replica.ReplicaId).WaitAsync(HangGuard);

        caller.Targets.Should().Equal(Target);
        calls.IsPublished(replica.ReplicaId).Should().BeTrue();
    }

    [Fact]
    public async Task A_call_to_a_replica_whose_process_was_lost_fails_as_session_ended()
    {
        var replicas = new PublishedReplicas();
        var calls = new PoolCalls(() => replicas, TestPoolLaunches.Child());
        var caller = new CountingCaller();
        var replica = replicas.Publish(caller);
        await replicas.LoseAsync();

        var call = () => CallAsync(calls, replica.ReplicaId);

        var failure = await call.Should().ThrowAsync<PoolCallException>();
        failure.Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        caller.Targets.Should().BeEmpty();
    }

    private static Task<PoolEmpty> CallAsync(PoolCalls calls, PoolReplicaId replicaId) =>
        calls.CallAsync(
            replicaId,
            Target,
            new PoolEmpty(),
            PoolProtocolJson.Default.PoolEmpty,
            PoolProtocolJson.Default.PoolEmpty,
            new PoolCallOptions(TimeSpan.FromSeconds(5)),
            CancellationToken.None);

    private sealed class CountingCaller : IPoolCaller
    {
        private readonly List<string> targets = [];

        public IReadOnlyList<string> Targets
        {
            get
            {
                lock (targets)
                {
                    return [.. targets];
                }
            }
        }

        public Task<TResponse> CallAsync<TRequest, TResponse>(
            string target,
            TRequest request,
            JsonTypeInfo<TRequest> requestInfo,
            JsonTypeInfo<TResponse> responseInfo,
            PoolCallOptions options,
            CancellationToken cancellationToken)
        {
            lock (targets)
            {
                targets.Add(target);
            }

            return Task.FromResult((TResponse)(object)new PoolEmpty());
        }
    }

    private sealed class PublishedReplicas : IPoolReplicas
    {
        private readonly CancellationTokenSource lost = new();
        private PoolReplica? current;

        public PoolReplica Publish(IPoolCaller caller)
        {
            var replica = new PoolReplica(PoolIds.Default, PoolReplicaId.New(), Environment.ProcessId, caller, lost.Token);
            current = replica;
            return replica;
        }

        public Task LoseAsync() => lost.CancelAsync();

        public PoolReplica? TryGetLocal(string poolId) => current;

        public PoolReplica? Find(PoolReplicaId replicaId) => current is { } replica && replica.ReplicaId == replicaId ? replica : null;

        public Task<PoolReplica> WaitForLocalAsync(string poolId, CancellationToken cancellationToken) =>
            Task.FromResult(current ?? throw new InvalidOperationException("No replica is published."));

        public void Abandon(PoolReplicaId replicaId, string reason) => current = null;
    }
}
