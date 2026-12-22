using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Grains;
using Xunit;

namespace Reeve.PluginHost.Tests.Envelope;

public sealed class HostReplicasTests : IDisposable
{
    private readonly FakeTimeProvider clock = new();
    private readonly ScriptedRegistry registry = new();
    private readonly BindingHomes homes = new();
    private readonly HostReplicas replicas;

    public HostReplicasTests() => replicas = new HostReplicas(registry, homes, clock, NullLogger.Instance);

    public void Dispose() => replicas.Dispose();

    [Fact]
    public async Task An_instance_keeps_its_replica_while_others_leave_and_moves_only_when_its_own_leaves()
    {
        await ReadAsync(true, Replica("a"), Replica("b"), Replica("c"));
        var instances = Enumerable.Range(1, 60).Select(number => new Guid(number, 0, 0, new byte[8])).ToList();
        var before = instances.ToDictionary(id => id, id => replicas.For(id)!.ReplicaId);
        before.Values.Distinct().Should().BeEquivalentTo("a", "b", "c");

        await ReadAsync(true, Replica("a"), Replica("c"));

        foreach (var instance in instances)
        {
            var now = replicas.For(instance)!.ReplicaId;
            if (before[instance] == "b")
            {
                now.Should().BeOneOf("a", "c");
            }
            else
            {
                now.Should().Be(before[instance]);
            }
        }
    }

    [Fact]
    public async Task A_registry_that_does_not_know_every_replica_yet_adds_to_the_list_and_removes_nobody()
    {
        await ReadAsync(true, Replica("a"), Replica("b", "old"));

        await ReadAsync(false, Replica("b", "new"), Replica("c"));

        replicas.Live.Select(replica => (replica.ReplicaId, replica.Incarnation)).Should().Equal(("a", ""), ("b", "new"), ("c", ""));
        await ReadAsync(true, Replica("b", "new"));
        replicas.Live.Select(replica => replica.ReplicaId).Should().Equal("b");
    }

    [Fact]
    public async Task A_failed_read_keeps_the_last_list()
    {
        await ReadAsync(true, Replica("a"));
        registry.Answer = () => throw new InvalidOperationException("The registry cannot be read.");

        await replicas.ReadAsync(CancellationToken.None);

        replicas.Find("a").Should().NotBeNull();
    }

    [Fact]
    public async Task An_unreachable_replica_is_passed_over_until_it_registers_with_a_new_incarnation()
    {
        await ReadAsync(true, Replica("a", "one"), Replica("b"));
        replicas.Unreachable(replicas.Find("a")!);

        replicas.Live.Select(replica => replica.ReplicaId).Should().Equal("b");
        await ReadAsync(true, Replica("a", "one"), Replica("b"));
        replicas.Live.Select(replica => replica.ReplicaId).Should().Equal("b");
        await ReadAsync(true, Replica("a", "two"), Replica("b"));

        replicas.Live.Select(replica => replica.ReplicaId).Should().Equal("a", "b");
    }

    [Fact]
    public async Task An_unreachable_replica_is_tried_again_after_a_while()
    {
        await ReadAsync(true, Replica("a"), Replica("b"));
        replicas.Unreachable(replicas.Find("a")!);

        clock.Advance(HostReplicas.PassedOver);

        replicas.Live.Select(replica => replica.ReplicaId).Should().Equal("a", "b");
    }

    [Fact]
    public async Task When_no_replica_is_reachable_every_registered_one_is_tried_again()
    {
        await ReadAsync(true, Replica("a"));
        replicas.Unreachable(replicas.Find("a")!);

        replicas.For(Guid.NewGuid()).Should().Be(Replica("a"));
    }

    [Fact]
    public async Task The_replica_after_the_one_that_was_tried_is_another_one_or_none()
    {
        var instance = Guid.NewGuid();
        await ReadAsync(true, Replica("a"), Replica("b"));
        var first = replicas.For(instance)!;

        replicas.For(instance, first)!.ReplicaId.Should().Be(first.ReplicaId == "a" ? "b" : "a");
        await ReadAsync(true, first);
        replicas.For(instance, first).Should().BeNull();
    }

    [Fact]
    public async Task Only_a_complete_list_tells_that_a_home_is_lost()
    {
        var lost = homes.LostOf("a", "one");

        await ReadAsync(false);
        lost.IsCancellationRequested.Should().BeFalse();
        await ReadAsync(true, Replica("a", "one"));
        lost.IsCancellationRequested.Should().BeFalse();
        await ReadAsync(true, Replica("a", "two"));

        lost.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task A_registry_that_does_not_answer_fails_the_read_after_the_read_interval()
    {
        registry.Pending = new TaskCompletionSource<LiveReplicas>();
        var read = replicas.ReadAsync(CancellationToken.None);
        await registry.Asked.Task;

        while (!read.IsCompleted)
        {
            clock.Advance(HostReplicas.ReadInterval);
            await Task.Yield();
        }

        await read;
        registry.Pending = null;
        await ReadAsync(true, Replica("a"));
        replicas.Live.Should().ContainSingle();
    }

    private static LiveReplica Replica(string id, string incarnation = "") => new(id, incarnation, null, null!);

    private Task ReadAsync(bool complete, params LiveReplica[] live)
    {
        registry.Answer = () => new LiveReplicas(complete, live);
        return replicas.ReadAsync(CancellationToken.None);
    }

    private sealed class ScriptedRegistry : IHostObservers
    {
        public Func<LiveReplicas> Answer { get; set; } = () => new LiveReplicas(true, []);

        public TaskCompletionSource<LiveReplicas>? Pending { get; set; }

        public TaskCompletionSource Asked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<LiveReplicas> LiveAsync(CancellationToken cancellationToken)
        {
            Asked.TrySetResult();
            return Pending?.Task ?? Task.FromResult(Answer());
        }
    }
}
