using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Leases;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;
using Reeve.PluginHost.Protocol;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Leases;

public sealed class PooledLeasesTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan Valid = TimeSpan.FromMilliseconds(27_000);

    private const string AcknowledgedLoss = "The pool acknowledged that a connection lease";
    private const string LeftAtHostStop = "left to lapse because the host is stopping";

    private static FakeTimedLease Lease(string resourceId = "bridge-1", TimeSpan? remaining = null) => new(resourceId, remaining ?? Valid);

    [Fact]
    public async Task An_acquired_lease_answers_its_id_and_the_remaining_validity_of_the_mutex()
    {
        await using var rig = await LeaseRig.StartAsync();
        var lease = Lease(remaining: Valid - TimeSpan.FromTicks(1));
        var binding = rig.NewBinding(ScriptedOwnership.Handing(lease));

        var answer = await rig.AcquireAsync(binding);

        answer.LeaseId.Should().MatchRegex("^[0-9a-f]{32}$");
        answer.ValidForMs.Should().Be(26_999);
        rig.Leases.HeldBy(binding).Should().Be(1);
        lease.Disposals.Should().Be(0);
    }

    [Fact]
    public async Task A_resource_a_peer_holds_answers_no_lease()
    {
        await using var rig = await LeaseRig.StartAsync();
        var binding = rig.NewBinding(ScriptedOwnership.Handing((IPluginConnectionLease?)null));

        var answer = await rig.AcquireAsync(binding);

        answer.Should().Be(new LeaseAcquireResponse(null, 0));
        rig.Leases.HeldBy(binding).Should().Be(0);
    }

    [Fact]
    public async Task A_lease_whose_acquire_was_cancelled_is_released()
    {
        await using var rig = await LeaseRig.StartAsync();
        var lease = Lease();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ownership = new ScriptedOwnership(async (_, _) =>
        {
            entered.SetResult();
            await proceed.Task;
            return lease;
        });
        var binding = rig.NewBinding(ownership);
        using var cancellation = new CancellationTokenSource();
        var acquiring = rig.Leases.AcquireAsync(binding, "bridge-1", cancellation.Token);
        await entered.Task.WaitAsync(LeaseRig.Guard);

        await cancellation.CancelAsync();
        proceed.SetResult();

        await acquiring.Invoking(task => task.WaitAsync(LeaseRig.Guard)).Should().ThrowAsync<OperationCanceledException>();
        await lease.Disposed.WaitAsync(HangGuard);
        rig.Leases.HeldBy(binding).Should().Be(0);
    }

    [Fact]
    public async Task An_acquire_that_returns_after_the_instance_was_unbound_is_released_and_refused_instance_unknown()
    {
        await using var rig = await LeaseRig.StartAsync();
        var lease = Lease();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ownership = new ScriptedOwnership(async (_, _) =>
        {
            entered.SetResult();
            await proceed.Task;
            return lease;
        });
        var binding = rig.NewBinding(ownership);
        var acquiring = rig.Leases.AcquireAsync(binding, "bridge-1", CancellationToken.None);
        await entered.Task.WaitAsync(LeaseRig.Guard);

        rig.Leases.Unbound(binding);
        proceed.SetResult();

        var refused = await acquiring.Invoking(task => task.WaitAsync(LeaseRig.Guard)).Should().ThrowAsync<PoolCallException>();
        refused.Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        await lease.Disposed.WaitAsync(HangGuard);
        rig.Leases.HeldBy(binding).Should().Be(0);
    }

    [Fact]
    public async Task A_lease_that_is_already_lost_is_released_and_answers_no_lease()
    {
        await using var rig = await LeaseRig.StartAsync();
        var lease = Lease();
        lease.Lose();
        var binding = rig.NewBinding(ScriptedOwnership.Handing(lease));

        var answer = await rig.AcquireAsync(binding);

        answer.Should().Be(new LeaseAcquireResponse(null, 0));
        await lease.Disposed.WaitAsync(HangGuard);
        rig.Leases.HeldBy(binding).Should().Be(0);
        rig.Calls.CountOf(LeaseTargets.Lost).Should().Be(0);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(0.9)]
    [InlineData(-5)]
    public async Task A_lease_with_no_validity_left_is_released_and_answers_no_lease(double remainingMs)
    {
        await using var rig = await LeaseRig.StartAsync();
        var lease = Lease(remaining: TimeSpan.FromMilliseconds(remainingMs));
        var binding = rig.NewBinding(ScriptedOwnership.Handing(lease));

        var answer = await rig.AcquireAsync(binding);

        answer.Should().Be(new LeaseAcquireResponse(null, 0));
        await lease.Disposed.WaitAsync(HangGuard);
        rig.Leases.HeldBy(binding).Should().Be(0);
    }

    [Fact]
    public async Task A_lease_acquired_while_the_replica_is_not_published_is_released_and_refused_instance_unknown()
    {
        await using var rig = await LeaseRig.StartAsync();
        var lease = Lease();
        var binding = rig.NewBinding(ScriptedOwnership.Handing(lease), PoolReplicaId.New());

        var acquire = () => rig.AcquireAsync(binding);

        (await acquire.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        await lease.Disposed.WaitAsync(HangGuard);
        rig.Leases.HeldBy(binding).Should().Be(0);
    }

    [Fact]
    public async Task A_lease_that_does_not_tell_its_validity_is_released_and_fails_host_failed()
    {
        await using var rig = await LeaseRig.StartAsync();
        var untimed = new UntimedLease();
        var binding = rig.NewBinding(ScriptedOwnership.Handing(untimed));

        var acquire = () => rig.AcquireAsync(binding);

        (await acquire.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(HostFaultCodes.HostFailed);
        await untimed.Disposed.WaitAsync(HangGuard);
        rig.Leases.HeldBy(binding).Should().Be(0);
    }

    [Fact]
    public async Task The_lease_after_the_limit_is_refused_as_a_reached_limit()
    {
        await using var rig = await LeaseRig.StartAsync();
        var ownership = ScriptedOwnership.Generating(resourceId => Lease(resourceId));
        var binding = rig.NewBinding(ownership);
        for (var index = 0; index < LeaseWireLimits.MaxLeasesPerInstance; index++)
        {
            (await rig.AcquireAsync(binding, $"bridge-{index}")).LeaseId.Should().NotBeNull();
        }

        var acquire = () => rig.AcquireAsync(binding, "one-too-many");

        var refused = await acquire.Should().ThrowAsync<PoolCallException>();
        refused.Which.Code.Should().Be(HostFaultCodes.LimitReached);
        refused.Which.Data[HostFaultData.Resource].Should().Be(HostLimitResources.Leases);
        refused.Which.Data[HostFaultData.Limit].Should().Be("256");
        ownership.Calls.Should().Be(LeaseWireLimits.MaxLeasesPerInstance);
        rig.Leases.HeldBy(binding).Should().Be(LeaseWireLimits.MaxLeasesPerInstance);
    }

    [Fact]
    public async Task A_check_answers_the_listed_leases_it_holds_and_leaves_out_the_rest()
    {
        await using var rig = await LeaseRig.StartAsync();
        var held = Lease("held", TimeSpan.FromMilliseconds(12_345.9));
        var lost = Lease("lost");
        var spent = Lease("spent");
        var binding = rig.NewBinding(ScriptedOwnership.Handing(held, lost, spent));
        var other = rig.NewBinding(ScriptedOwnership.Handing(Lease("other")));
        var heldId = (await rig.AcquireAsync(binding, "held")).LeaseId!;
        var lostId = (await rig.AcquireAsync(binding, "lost")).LeaseId!;
        var spentId = (await rig.AcquireAsync(binding, "spent")).LeaseId!;
        var otherId = (await rig.AcquireAsync(other, "other")).LeaseId!;
        lost.Lose();
        spent.Remaining = TimeSpan.Zero;

        var answer = rig.Leases.Check(binding, [heldId, lostId, spentId, otherId, "unknown", heldId]);

        answer.Held.Should().Equal(new LeaseValidity(heldId, 12_345));
    }

    [Fact]
    public async Task A_check_listing_more_than_the_limit_is_refused_malformed_request()
    {
        await using var rig = await LeaseRig.StartAsync();
        var binding = rig.NewBinding(ScriptedOwnership.Handing());
        var ids = Enumerable.Range(0, LeaseWireLimits.MaxLeasesPerInstance + 1).Select(index => $"id-{index}").ToList();

        var check = () => rig.Leases.Check(binding, ids);

        check.Should().Throw<PoolCallException>().Which.Code.Should().Be(PoolCallCodes.MalformedRequest);
    }

    [Fact]
    public async Task A_release_disposes_the_lease_and_a_second_release_does_nothing()
    {
        await using var rig = await LeaseRig.StartAsync();
        var lease = Lease();
        var binding = rig.NewBinding(ScriptedOwnership.Handing(lease));
        var other = rig.NewBinding(ScriptedOwnership.Handing());
        var id = (await rig.AcquireAsync(binding)).LeaseId!;

        await rig.Leases.ReleaseAsync(other, id);
        lease.Disposals.Should().Be(0);
        await rig.Leases.ReleaseAsync(binding, id);
        await rig.Leases.ReleaseAsync(binding, id);

        lease.Disposals.Should().Be(1);
        rig.Leases.HeldBy(binding).Should().Be(0);
    }

    [Fact]
    public async Task A_lease_no_check_listed_for_one_time_to_live_is_released()
    {
        await using var rig = await LeaseRig.StartAsync();
        var lease = Lease();
        var binding = rig.NewBinding(ScriptedOwnership.Handing(lease));
        await rig.AcquireAsync(binding);

        rig.Time.Advance(rig.Mutex.TimeToLive - TimeSpan.FromMilliseconds(1));
        rig.Leases.HeldBy(binding).Should().Be(1);
        rig.Time.Advance(TimeSpan.FromMilliseconds(1));

        await lease.Disposed.WaitAsync(HangGuard);
        rig.Leases.HeldBy(binding).Should().Be(0);
        var warning = rig.Logger.Logged.Should().ContainSingle(entry => entry.Level == LogLevel.Warning).Subject;
        warning.Message.Should().Contain(binding.InstanceId.ToString("N"));
    }

    [Fact]
    public async Task A_check_keeps_a_listed_lease_from_that_release()
    {
        await using var rig = await LeaseRig.StartAsync();
        var lease = Lease();
        var binding = rig.NewBinding(ScriptedOwnership.Handing(lease));
        var id = (await rig.AcquireAsync(binding)).LeaseId!;
        var margin = TimeSpan.FromSeconds(1);

        rig.Time.Advance(rig.Mutex.TimeToLive - margin);
        rig.Leases.Check(binding, [id]).Held.Should().ContainSingle();
        rig.Time.Advance(rig.Mutex.TimeToLive - margin);
        rig.Leases.HeldBy(binding).Should().Be(1);
        lease.Disposals.Should().Be(0);
        rig.Time.Advance(margin);

        await lease.Disposed.WaitAsync(HangGuard);
        rig.Leases.HeldBy(binding).Should().Be(0);
    }

    [Fact]
    public async Task A_lost_lease_is_told_to_the_pool_and_is_not_disposed_by_the_backend()
    {
        await using var rig = await LeaseRig.StartAsync();
        var lease = Lease();
        var binding = rig.NewBinding(ScriptedOwnership.Handing(lease));
        var id = (await rig.AcquireAsync(binding)).LeaseId!;
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Calls.OnAnswered(LeaseTargets.Lost, () => answered.TrySetResult());

        await rig.LoseAsync(lease);

        await rig.WhenNoticedAsync();
        await answered.Task.WaitAsync(LeaseRig.Guard);
        (await rig.Logger.WaitForAsync(AcknowledgedLoss, LeaseRig.Guard)).Should().NotBeNull();
        var notice = rig.Notices.Should().ContainSingle().Subject;
        notice.InstanceId.Should().Be(binding.InstanceId);
        notice.LeaseIds.Should().Equal(id);
        rig.Calls.ClassOf(LeaseTargets.Lost).Should().Equal(PoolCallClass.Reserved);
        lease.Disposals.Should().Be(0);
        rig.Leases.HeldBy(binding).Should().Be(1);
        rig.Replicas.Abandoned.Should().BeEmpty();
        await rig.Replicas.LoseAsync();
        rig.Time.Advance(rig.Mutex.TimeToLive - PooledLeaseLimits.LossBatchWindow - TimeSpan.FromMilliseconds(1));
        lease.Disposals.Should().Be(0);
        rig.Leases.HeldBy(binding).Should().Be(1);
        await rig.Leases.ReleaseAsync(binding, id);
        lease.Disposals.Should().Be(1);
    }

    [Fact]
    public async Task A_loss_notice_is_acknowledged_while_eight_urgent_calls_are_parked()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allParked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parked = 0;
        await using var rig = await LeaseRig.StartAsync(configure: pool => pool.Handle(
            "test.park",
            PoolProtocolJson.Default.PoolEmpty,
            PoolProtocolJson.Default.PoolEmpty,
            async (_, _, _) =>
            {
                if (Interlocked.Increment(ref parked) == PoolCallLimits.MaxUrgentOutstanding)
                {
                    allParked.TrySetResult();
                }

                await release.Task;
                return new PoolEmpty();
            }));
        var holding = Enumerable.Range(0, PoolCallLimits.MaxUrgentOutstanding)
            .Select(_ => rig.Calls.CallAsync(
                "test.park",
                new PoolEmpty(),
                PoolProtocolJson.Default.PoolEmpty,
                PoolProtocolJson.Default.PoolEmpty,
                new PoolCallOptions(Class: PoolCallClass.Urgent),
                CancellationToken.None))
            .ToList();
        try
        {
            await allParked.Task.WaitAsync(LeaseRig.Guard);
            var lease = Lease();
            var binding = rig.NewBinding(ScriptedOwnership.Handing(lease));
            await rig.AcquireAsync(binding);

            await rig.LoseAsync(lease);
            await rig.WhenNoticedAsync();
            (await rig.Logger.WaitForAsync(AcknowledgedLoss, LeaseRig.Guard)).Should().NotBeNull();
            rig.Time.Advance(PooledLeaseLimits.LossDeliveryDeadline);

            rig.Replicas.Abandoned.Should().BeEmpty();
        }
        finally
        {
            release.TrySetResult();
        }

        await Task.WhenAll(holding).WaitAsync(LeaseRig.Guard);
    }

    [Fact]
    public async Task Losing_many_leases_of_one_instance_sends_one_notice()
    {
        await using var rig = await LeaseRig.StartAsync();
        var leases = Enumerable.Range(0, 10).Select(number => Lease($"resource-{number}")).ToArray();
        var binding = rig.NewBinding(ScriptedOwnership.Handing(leases));
        var ids = new List<string>();
        for (var number = 0; number < leases.Length; number++)
        {
            ids.Add((await rig.AcquireAsync(binding, $"resource-{number}")).LeaseId!);
        }

        await rig.LoseAsync(leases);
        await rig.WhenNoticedAsync();

        (await rig.Logger.WaitForAsync(AcknowledgedLoss, LeaseRig.Guard)).Should().NotBeNull();
        rig.Calls.CountOf(LeaseTargets.Lost).Should().Be(1);
        rig.Notices.Should().ContainSingle().Which.LeaseIds.Should().BeEquivalentTo(ids);
    }

    [Fact]
    public async Task Leases_lost_for_two_instances_send_one_notice_each()
    {
        await using var rig = await LeaseRig.StartAsync();
        var first = new[] { Lease("a1"), Lease("a2") };
        var second = new[] { Lease("b1"), Lease("b2") };
        var firstBinding = rig.NewBinding(ScriptedOwnership.Handing(first));
        var secondBinding = rig.NewBinding(ScriptedOwnership.Handing(second));
        await rig.AcquireAsync(firstBinding, "a1");
        await rig.AcquireAsync(firstBinding, "a2");
        await rig.AcquireAsync(secondBinding, "b1");
        await rig.AcquireAsync(secondBinding, "b2");

        await rig.LoseAsync(windows: 2, [.. first, .. second]);
        await rig.WhenNoticedAsync(2);

        rig.Notices.Select(notice => (notice.InstanceId, notice.LeaseIds.Count)).Should().BeEquivalentTo(
            [(firstBinding.InstanceId, 2), (secondBinding.InstanceId, 2)]);
    }

    [Fact]
    public async Task An_acquire_cancelled_after_the_backend_granted_it_frees_the_resource_within_one_time_to_live()
    {
        await using var rig = await LeaseRig.StartAsync();
        var resource = new SingleResource();
        var firstReplica = rig.NewBinding(ScriptedOwnership.Generating(resource.TryTake));
        var secondReplica = rig.NewBinding(ScriptedOwnership.Generating(resource.TryTake));
        using var cancellation = new CancellationTokenSource();
        var granted = await rig.AcquireAsync(firstReplica, "bridge-1", cancellation.Token);
        await cancellation.CancelAsync();
        granted.LeaseId.Should().NotBeNull();

        (await rig.AcquireAsync(secondReplica)).LeaseId.Should().BeNull();
        rig.Time.Advance(rig.Mutex.TimeToLive - TimeSpan.FromMilliseconds(1));
        (await rig.AcquireAsync(secondReplica)).LeaseId.Should().BeNull();
        rig.Time.Advance(TimeSpan.FromMilliseconds(1));
        await resource.Holder!.Disposed;
        rig.Time.Advance(PoolDeadlines.LeaseCheckInterval);

        (await rig.AcquireAsync(secondReplica)).LeaseId.Should().NotBeNull();
    }

    [Fact]
    public async Task An_acknowledged_lost_lease_is_released_at_the_time_to_live_when_the_pool_never_releases_it()
    {
        await using var rig = await LeaseRig.StartAsync();
        var lease = Lease();
        var binding = rig.NewBinding(ScriptedOwnership.Handing(lease));
        await rig.AcquireAsync(binding);
        await rig.LoseAsync(lease);
        (await rig.Logger.WaitForAsync(AcknowledgedLoss, LeaseRig.Guard)).Should().NotBeNull();

        rig.Time.Advance(rig.Mutex.TimeToLive - PooledLeaseLimits.LossBatchWindow - TimeSpan.FromMilliseconds(1));
        lease.Disposals.Should().Be(0);
        rig.Time.Advance(TimeSpan.FromMilliseconds(1));

        await lease.Disposed.WaitAsync(HangGuard);
        rig.Leases.HeldBy(binding).Should().Be(0);
    }

    [Fact]
    public async Task A_loss_the_pool_does_not_acknowledge_in_2_seconds_abandons_the_replica()
    {
        await using var rig = await LeaseRig.StartAsync();
        rig.OnNotice((_, cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken));
        var lease = Lease();
        var binding = rig.NewBinding(ScriptedOwnership.Handing(lease));
        await rig.AcquireAsync(binding);
        await rig.LoseAsync(lease);
        await rig.WhenNoticedAsync();

        rig.Time.Advance(PooledLeaseLimits.LossDeliveryDeadline);

        await rig.Replicas.WhenAbandonedAsync();
        rig.Replicas.Abandoned.Should().Equal((rig.Replicas.ReplicaId, "it did not acknowledge a lost connection lease"));
        lease.Disposals.Should().Be(0);
        await rig.Replicas.LoseAsync();
        await lease.Disposed.WaitAsync(HangGuard);
    }

    [Fact]
    public async Task A_replica_abandoned_while_a_loss_notice_is_being_sent_is_not_abandoned_again()
    {
        await using var rig = await LeaseRig.StartAsync();
        var lease = Lease();
        var binding = rig.NewBinding(ScriptedOwnership.Handing(lease));
        await rig.AcquireAsync(binding);
        var found = rig.Replicas.FindCalls;
        rig.Replicas.UnpublishAfterNextFind();

        await rig.LoseAsync(lease);
        await rig.Replicas.WhenFoundAsync(found + 2);
        await rig.Replicas.LoseAsync();

        await lease.Disposed;
        rig.Replicas.Abandoned.Should().BeEmpty();
        rig.Logger.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Error);
        rig.Notices.Should().BeEmpty();
    }

    [Fact]
    public async Task A_loss_the_pool_does_not_acknowledge_while_the_host_is_stopping_abandons_nothing()
    {
        await using var rig = await LeaseRig.StartAsync();
        rig.OnNotice((_, cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken));
        var lease = Lease();
        var binding = rig.NewBinding(ScriptedOwnership.Handing(lease));
        await rig.AcquireAsync(binding);
        await rig.LoseAsync(lease);
        await rig.WhenNoticedAsync();
        rig.Lifetime.Stop();

        rig.Time.Advance(PooledLeaseLimits.LossDeliveryDeadline);

        (await rig.Logger.WaitForAsync(LeftAtHostStop, LeaseRig.Guard)).Should().NotBeNull();
        rig.Replicas.Abandoned.Should().BeEmpty();
        lease.Disposals.Should().Be(0);
        rig.Leases.HeldBy(binding).Should().Be(1);
    }

    [Fact]
    public async Task An_unbind_the_pool_does_not_acknowledge_while_the_host_is_stopping_abandons_nothing()
    {
        await using var rig = await LeaseRig.StartAsync();
        rig.OnNotice((_, cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken));
        var lease = Lease();
        var binding = rig.NewBinding(ScriptedOwnership.Handing(lease));
        await rig.AcquireAsync(binding);
        rig.Leases.Unbound(binding);
        await rig.WhenNoticedAsync();
        rig.Lifetime.Stop();

        rig.Time.Advance(PooledLeaseLimits.LossDeliveryDeadline);

        (await rig.Logger.WaitForAsync(LeftAtHostStop, LeaseRig.Guard)).Should().NotBeNull();
        rig.Replicas.Abandoned.Should().BeEmpty();
        lease.Disposals.Should().Be(0);
    }

    [Fact]
    public async Task A_pool_that_no_longer_has_the_instance_counts_as_acknowledging()
    {
        await using var rig = await LeaseRig.StartAsync();
        rig.OnNotice((_, _) => throw new PoolCallException(PluginCallCodes.InstanceUnknown, "The instance is not bound."));
        var lease = Lease();
        var binding = rig.NewBinding(ScriptedOwnership.Handing(lease));
        await rig.AcquireAsync(binding);

        rig.Leases.Unbound(binding);

        await lease.Disposed.WaitAsync(HangGuard);
        await rig.WhenNoticedAsync();
        rig.Replicas.Abandoned.Should().BeEmpty();
    }

    [Fact]
    public async Task A_pool_that_no_longer_has_the_instance_counts_as_acknowledging_a_lost_lease()
    {
        await using var rig = await LeaseRig.StartAsync();
        rig.OnNotice((_, _) => throw new PoolCallException(PluginCallCodes.InstanceUnknown, "The instance is not bound."));
        var lease = Lease();
        var binding = rig.NewBinding(ScriptedOwnership.Handing(lease));
        await rig.AcquireAsync(binding);

        await rig.LoseAsync(lease);

        await rig.WhenNoticedAsync();
        (await rig.Logger.WaitForAsync(AcknowledgedLoss, LeaseRig.Guard)).Should().NotBeNull();
        rig.Replicas.Abandoned.Should().BeEmpty();
        lease.Disposals.Should().Be(0);
        rig.Leases.HeldBy(binding).Should().Be(1);
    }

    [Fact]
    public async Task A_lost_lease_whose_replica_is_not_published_sends_no_call_and_is_disposed_when_lost_is_cancelled()
    {
        await using var rig = await LeaseRig.StartAsync();
        var lease = Lease();
        var binding = rig.NewBinding(ScriptedOwnership.Handing(lease));
        await rig.AcquireAsync(binding);
        rig.Replicas.Unpublish();
        var found = rig.Replicas.FindCalls;

        await rig.LoseAsync(lease);
        await rig.Replicas.WhenFoundAsync(found + 1);
        lease.Disposals.Should().Be(0);
        rig.Leases.HeldBy(binding).Should().Be(1);
        await rig.Replicas.LoseAsync();

        await lease.Disposed.WaitAsync(HangGuard);
        rig.Calls.CountOf(LeaseTargets.Lost).Should().Be(0);
        rig.Replicas.Abandoned.Should().BeEmpty();
    }

    [Fact]
    public async Task Unbinding_tells_the_pool_and_then_releases_every_lease_of_the_instance()
    {
        await using var rig = await LeaseRig.StartAsync();
        var acknowledge = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.OnNotice((_, _) => acknowledge.Task);
        var first = Lease("first");
        var second = Lease("second");
        var bystander = Lease("bystander");
        var binding = rig.NewBinding(ScriptedOwnership.Handing(first, second));
        var other = rig.NewBinding(ScriptedOwnership.Handing(bystander));
        var firstId = (await rig.AcquireAsync(binding, "first")).LeaseId!;
        var secondId = (await rig.AcquireAsync(binding, "second")).LeaseId!;
        await rig.AcquireAsync(other, "bystander");

        rig.Leases.Unbound(binding);

        rig.Leases.HeldBy(binding).Should().Be(0);
        await rig.WhenNoticedAsync();
        var notice = rig.Notices.Should().ContainSingle().Subject;
        notice.InstanceId.Should().Be(binding.InstanceId);
        notice.LeaseIds.Should().BeEquivalentTo([firstId, secondId]);
        first.Disposals.Should().Be(0);
        second.Disposals.Should().Be(0);
        acknowledge.SetResult();
        await first.Disposed.WaitAsync(HangGuard);
        await second.Disposed.WaitAsync(HangGuard);
        bystander.Disposals.Should().Be(0);
        rig.Leases.HeldBy(other).Should().Be(1);
        rig.Calls.ClassOf(LeaseTargets.Lost).Should().Equal(PoolCallClass.Reserved);
    }

    [Fact]
    public async Task Unbinding_an_instance_with_several_leases_sends_one_notice_that_names_them_all()
    {
        await using var rig = await LeaseRig.StartAsync();
        var binding = rig.NewBinding(ScriptedOwnership.Handing(Lease("first"), Lease("second"), Lease("third")));
        var ids = new[]
        {
            (await rig.AcquireAsync(binding, "first")).LeaseId!,
            (await rig.AcquireAsync(binding, "second")).LeaseId!,
            (await rig.AcquireAsync(binding, "third")).LeaseId!,
        };

        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Calls.OnAnswered(LeaseTargets.Lost, () => answered.TrySetResult());

        rig.Leases.Unbound(binding);

        await rig.WhenNoticedAsync();
        await answered.Task.WaitAsync(LeaseRig.Guard);
        rig.Calls.CountOf(LeaseTargets.Lost).Should().Be(1);
        rig.Notices.Should().ContainSingle().Which.LeaseIds.Should().BeEquivalentTo(ids);
    }

    [Fact]
    public async Task Unbinding_after_the_pool_was_lost_releases_at_once_without_a_call()
    {
        await using var rig = await LeaseRig.StartAsync();
        var lease = Lease();
        var binding = rig.NewBinding(ScriptedOwnership.Handing(lease));
        await rig.AcquireAsync(binding);
        await rig.Replicas.LoseAsync();

        rig.Leases.Unbound(binding);

        await lease.Disposed.WaitAsync(HangGuard);
        rig.Calls.CountOf(LeaseTargets.Lost).Should().Be(0);
        rig.Replicas.Abandoned.Should().BeEmpty();
    }

    [Fact]
    public async Task Unbinding_a_pool_that_does_not_acknowledge_abandons_it_and_releases_only_after_lost()
    {
        await using var rig = await LeaseRig.StartAsync();
        rig.OnNotice((_, cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken));
        var lease = Lease();
        var binding = rig.NewBinding(ScriptedOwnership.Handing(lease));
        await rig.AcquireAsync(binding);
        rig.Leases.Unbound(binding);
        await rig.WhenNoticedAsync();

        rig.Time.Advance(PooledLeaseLimits.LossDeliveryDeadline);

        await rig.Replicas.WhenAbandonedAsync();
        rig.Replicas.Abandoned.Should().Equal((rig.Replicas.ReplicaId, "it did not acknowledge a lost connection lease"));
        lease.Disposals.Should().Be(0);
        await rig.Replicas.LoseAsync();
        await lease.Disposed.WaitAsync(HangGuard);
    }

    [Fact]
    public async Task Unbinding_a_replica_that_is_not_published_releases_only_after_lost()
    {
        await using var rig = await LeaseRig.StartAsync();
        var lease = Lease();
        var binding = rig.NewBinding(ScriptedOwnership.Handing(lease));
        await rig.AcquireAsync(binding);
        rig.Replicas.Unpublish();
        var found = rig.Replicas.FindCalls;

        rig.Leases.Unbound(binding);
        await rig.Replicas.WhenFoundAsync(found + 1);
        lease.Disposals.Should().Be(0);
        await rig.Replicas.LoseAsync();

        await lease.Disposed.WaitAsync(HangGuard);
        rig.Calls.CountOf(LeaseTargets.Lost).Should().Be(0);
    }

    [Fact]
    public async Task A_lease_is_not_released_for_a_lost_replica_while_the_host_is_stopping()
    {
        await using var rig = await LeaseRig.StartAsync();
        var lease = Lease();
        var binding = rig.NewBinding(ScriptedOwnership.Handing(lease));
        await rig.AcquireAsync(binding);
        rig.Replicas.Unpublish();
        var found = rig.Replicas.FindCalls;
        rig.Leases.Unbound(binding);
        await rig.Replicas.WhenFoundAsync(found + 1);

        rig.Lifetime.Stop();
        await rig.Replicas.LoseAsync();

        (await rig.Logger.WaitForAsync(LeftAtHostStop, LeaseRig.Guard)).Should().NotBeNull();
        lease.Disposals.Should().Be(0);
        rig.Calls.CountOf(LeaseTargets.Lost).Should().Be(0);
    }

    [Fact]
    public async Task A_lease_is_not_released_on_unbind_when_the_replica_was_lost_before_the_host_stopped()
    {
        await using var rig = await LeaseRig.StartAsync();
        var lease = Lease();
        var binding = rig.NewBinding(ScriptedOwnership.Handing(lease));
        await rig.AcquireAsync(binding);
        rig.Lifetime.Stop();
        await rig.Replicas.LoseAsync();

        rig.Leases.Unbound(binding);

        (await rig.Logger.WaitForAsync(LeftAtHostStop, LeaseRig.Guard)).Should().NotBeNull();
        lease.Disposals.Should().Be(0);
        rig.Calls.CountOf(LeaseTargets.Lost).Should().Be(0);
    }

    [Fact]
    public async Task A_lost_lease_with_no_replica_to_call_is_not_released_while_the_host_is_stopping()
    {
        await using var rig = await LeaseRig.StartAsync();
        var lease = Lease();
        var binding = rig.NewBinding(ScriptedOwnership.Handing(lease));
        await rig.AcquireAsync(binding);
        rig.Replicas.Unpublish();
        var found = rig.Replicas.FindCalls;
        await rig.LoseAsync(lease);
        await rig.Replicas.WhenFoundAsync(found + 1);

        rig.Lifetime.Stop();
        await rig.Replicas.LoseAsync();

        (await rig.Logger.WaitForAsync(LeftAtHostStop, LeaseRig.Guard)).Should().NotBeNull();
        lease.Disposals.Should().Be(0);
        rig.Leases.HeldBy(binding).Should().Be(1);
        rig.Calls.CountOf(LeaseTargets.Lost).Should().Be(0);
    }

    [Fact]
    public async Task A_disposal_that_fails_does_not_keep_the_other_leases_held()
    {
        await using var rig = await LeaseRig.StartAsync();
        var failing = new FakeTimedLease("failing", Valid) { DisposalFails = true };
        var healthy = Lease("healthy");
        var binding = rig.NewBinding(ScriptedOwnership.Handing(failing, healthy));
        await rig.AcquireAsync(binding, "failing");
        await rig.AcquireAsync(binding, "healthy");
        await rig.Replicas.LoseAsync();

        rig.Leases.Unbound(binding);

        await failing.Disposed.WaitAsync(HangGuard);
        await healthy.Disposed.WaitAsync(HangGuard);
        (await rig.Logger.WaitForAsync("could not be released", LeaseRig.Guard)).Should().NotBeNull();
        rig.Logger.Logged.Should().Contain(entry => entry.Level == LogLevel.Error && entry.Exception is InvalidOperationException);
    }

    [Fact]
    public async Task Unbinding_a_binding_that_holds_nothing_calls_nothing()
    {
        await using var rig = await LeaseRig.StartAsync();
        var binding = rig.NewBinding(ScriptedOwnership.Handing());

        rig.Leases.Unbound(binding);

        rig.Calls.CountOf(LeaseTargets.Lost).Should().Be(0);
        rig.Leases.HeldBy(binding).Should().Be(0);
    }

    private sealed class UntimedLease : IPluginConnectionLease
    {
        private readonly TaskCompletionSource disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string ResourceId => "untimed";

        public Task Disposed => disposed.Task.WaitAsync(LeaseRig.Guard);

        public Task<bool> IsStillOwnedAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

        public ValueTask DisposeAsync()
        {
            disposed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class SingleResource
    {
        private readonly Lock gate = new();

        public FakeTimedLease? Holder { get; private set; }

        public IPluginConnectionLease? TryTake(string resourceId)
        {
            lock (gate)
            {
                if (Holder is { Disposals: 0 })
                {
                    return null;
                }

                return Holder = Lease(resourceId);
            }
        }
    }
}
