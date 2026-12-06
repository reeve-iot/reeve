using AwesomeAssertions;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Tests.Plugins.Cluster.HolderCalls;
using Reeve.Infrastructure.Tests.Cluster.Mutex;
using Reeve.PluginAbstractions.Cluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster;

public sealed class PluginConnectionOwnershipTests
{
    private static readonly Guid Instance = Guid.Parse("00000000-0000-0000-0000-0000000000c1");
    private const string PluginType = "esphome";

    private static PluginConnectionOwnership Ownership(MutexRig rig, HolderCallRig? calls = null) =>
        new(rig.Provider, (calls ?? new HolderCallRig()).Calls, PluginType, Instance);

    private static PluginConnectionOwnership PeerOwnership(PeerReplica peer) => new(peer.Provider, new HolderCallRig("replica-peer").Calls, PluginType, Instance);

    private static async Task<IPluginConnectionLease?> AcquireAsync(PluginConnectionOwnership ownership, string resource = "device-1") =>
        await ownership.TryAcquireAsync(resource).WaitAsync(MutexRig.Bound);

    [Fact]
    public async Task Acquire_on_a_free_key_grants_a_lease_on_the_plugin_instance_resource_key()
    {
        await using var rig = new MutexRig();

        await using var lease = await AcquireAsync(Ownership(rig));

        lease.Should().NotBeNull();
        lease!.ResourceId.Should().Be("device-1");
        rig.Slots.Acquires.Single().Key.Should().Be($"plugin-conn:{PluginType}:{Instance:N}:device-1");
        Ownership(rig).IsMultiReplica.Should().BeTrue("a single node leases its connections through the cluster too");
    }

    [Fact]
    public async Task The_lease_reports_the_remaining_validity_of_its_mutex()
    {
        await using var rig = new MutexRig();
        await using var lease = await AcquireAsync(Ownership(rig));
        var timed = lease.Should().BeAssignableTo<ITimedConnectionLease>().Subject;
        timed.RemainingValidity.Should().Be(TimeSpan.FromSeconds(27));

        await rig.AdvanceAsync(TimeSpan.FromSeconds(4));

        timed.RemainingValidity.Should().Be(TimeSpan.FromSeconds(23));
        await timed.DisposeAsync().AsTask().WaitAsync(MutexRig.Bound);
        timed.RemainingValidity.Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public async Task A_held_lease_refuses_a_peer_and_the_same_replica()
    {
        await using var rig = new MutexRig();
        var peer = new PeerReplica(rig);
        await using var held = await AcquireAsync(Ownership(rig));

        (await AcquireAsync(PeerOwnership(peer))).Should().BeNull("the resource is held by another replica");
        (await AcquireAsync(Ownership(rig))).Should().BeNull("a lease is not re-entrant");
        (await AcquireAsync(Ownership(rig), "device-2")).Should().NotBeNull("another resource is another key");
    }

    [Fact]
    public async Task At_one_replica_a_plugin_acquires_once_the_replica_serves()
    {
        await using var rig = new MutexRig(phase: ReplicaPhase.Fencing);
        var ownership = Ownership(rig);

        (await AcquireAsync(ownership)).Should().BeNull("a replica that is not serving leases nothing");
        rig.Slots.Acquires.Should().BeEmpty("the refusal needs no round trip");

        rig.Phase.Set(ReplicaPhase.Serving);

        await using var lease = await AcquireAsync(ownership);
        lease.Should().NotBeNull();
    }

    [Fact]
    public async Task IsStillOwned_is_true_while_held_and_false_once_lost()
    {
        await using var rig = new MutexRig();
        await using var lease = await AcquireAsync(Ownership(rig));

        (await lease!.IsStillOwnedAsync()).Should().BeTrue();

        rig.Phase.Set(ReplicaPhase.Fencing);
        await Lost(lease);

        (await lease.IsStillOwnedAsync()).Should().BeFalse("a connection that polls must self-fence");
    }

    [Fact]
    public async Task Lost_fires_at_a_fence()
    {
        await using var rig = new MutexRig();
        await using var lease = await AcquireAsync(Ownership(rig));
        lease!.Lost.IsCancellationRequested.Should().BeFalse();

        rig.Phase.Set(ReplicaPhase.Fencing);

        await Lost(lease);
    }

    [Fact]
    public async Task Lost_fires_when_the_slot_ended()
    {
        await using var rig = new MutexRig();
        await using var lease = await AcquireAsync(Ownership(rig));
        rig.Slots.RenewScript = (_, _) => Task.FromResult(SlotRenewResult.Ended);

        await rig.TickAsync();

        await Lost(lease!);
    }

    [Fact]
    public async Task Lost_fires_at_drain_start_and_the_peer_waits_for_the_dispose()
    {
        await using var rig = new MutexRig();
        var peer = new PeerReplica(rig);
        var lease = await AcquireAsync(Ownership(rig));

        rig.Phase.Set(ReplicaPhase.Draining);
        await Lost(lease!);

        (await AcquireAsync(PeerOwnership(peer))).Should().BeNull("the slot stays held until the plugin closes the connection and disposes");

        await lease!.DisposeAsync().AsTask().WaitAsync(MutexRig.Bound);

        await using var taken = await AcquireAsync(PeerOwnership(peer));
        taken.Should().NotBeNull();
    }

    [Fact]
    public async Task A_disposed_lease_lets_a_peer_acquire()
    {
        await using var rig = new MutexRig();
        var peer = new PeerReplica(rig);
        var lease = await AcquireAsync(Ownership(rig));
        (await AcquireAsync(PeerOwnership(peer))).Should().BeNull();

        await lease!.DisposeAsync().AsTask().WaitAsync(MutexRig.Bound);

        lease.Lost.IsCancellationRequested.Should().BeTrue("a disposed lease reads lost for ever");
        await using var taken = await AcquireAsync(PeerOwnership(peer));
        taken.Should().NotBeNull();
    }

    [Fact]
    public async Task A_lease_without_an_override_reads_none_for_lost()
    {
        IPluginConnectionLease minimal = new LeaseWithoutLost();

        minimal.Lost.CanBeCanceled.Should().BeFalse("an implementer written before Lost keeps compiling and polls IsStillOwnedAsync");
        (await minimal.IsStillOwnedAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task A_held_lease_is_known_to_this_replica_until_it_is_lost()
    {
        await using var rig = new MutexRig();
        var calls = new HolderCallRig();
        var ownership = Ownership(rig, calls);
        await using var lease = await AcquireAsync(ownership);

        (await calls.Leases.HoldsAsync(ownership.LockKey("device-1"), CancellationToken.None)).Should().BeTrue();
        (await calls.Leases.HoldsAsync(ownership.LockKey("device-2"), CancellationToken.None)).Should().BeFalse();

        rig.Phase.Set(ReplicaPhase.Fencing);
        await Lost(lease!);

        (await calls.Leases.HoldsAsync(ownership.LockKey("device-1"), CancellationToken.None)).Should().BeFalse("a lost lease serves no forwarded call");
    }

    [Fact]
    public async Task A_disposed_lease_is_no_longer_known_to_this_replica()
    {
        await using var rig = new MutexRig();
        var calls = new HolderCallRig();
        var ownership = Ownership(rig, calls);
        var lease = await AcquireAsync(ownership);

        await lease!.DisposeAsync().AsTask().WaitAsync(MutexRig.Bound);

        (await calls.Leases.HoldsAsync(ownership.LockKey("device-1"), CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task A_lease_released_and_acquired_again_is_known_by_its_new_tenure()
    {
        await using var rig = new MutexRig();
        var calls = new HolderCallRig();
        var ownership = Ownership(rig, calls);
        var first = await AcquireAsync(ownership);
        await first!.DisposeAsync().AsTask().WaitAsync(MutexRig.Bound);

        await using var second = await AcquireAsync(ownership);

        (await calls.Leases.HoldsAsync(ownership.LockKey("device-1"), CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task An_implementer_without_holder_calls_says_the_host_does_not_carry_them()
    {
        IPluginConnectionOwnership minimal = new OwnershipWithoutResync();

        var act = () => minimal.TriggerResyncOnHolderAsync("device-1", CancellationToken.None);

        await act.Should().ThrowAsync<NotSupportedException>();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Acquire_rejects_null_or_empty_resourceId(string? resourceId)
    {
        await using var rig = new MutexRig();

        var act = async () => await Ownership(rig).TryAcquireAsync(resourceId!);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    private static Task Lost(IPluginConnectionLease lease)
    {
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lease.Lost.UnsafeRegister(_ => lost.TrySetResult(), null);
        return lost.Task.WaitAsync(MutexRig.Bound);
    }

    private sealed class OwnershipWithoutResync : IPluginConnectionOwnership
    {
        public bool IsMultiReplica => false;

        public Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IPluginConnectionLease?>(null);
    }

    private sealed class LeaseWithoutLost : IPluginConnectionLease
    {
        public string ResourceId => "minimal";

        public Task<bool> IsStillOwnedAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
