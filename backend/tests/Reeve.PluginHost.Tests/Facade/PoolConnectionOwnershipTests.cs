using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Tests.Facade;

public sealed class PoolConnectionOwnershipTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public async Task An_empty_resource_id_is_an_argument_exception_without_a_call(string? resourceId)
    {
        await using var rig = new Rig();

        var acquire = () => rig.Ownership.TryAcquireAsync(resourceId!);

        await acquire.Should().ThrowAsync<ArgumentException>();
        rig.Caller.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task An_acquire_carries_the_instance_as_owner_and_no_lane()
    {
        await using var rig = new Rig();
        rig.AnswerAcquire("lease-1", 27_000);

        await rig.Ownership.TryAcquireAsync("resource-1");

        var call = rig.Caller.CallsTo(LeaseTargets.Acquire).Should().ContainSingle().Subject;
        call.Request.Should().Be(new LeaseAcquireRequest(rig.InstanceId, "resource-1"));
        call.Options.Should().Be(new PoolCallOptions(PoolHostServices.CallDeadline, null, rig.InstanceId.ToString("N")));
    }

    [Fact]
    public async Task A_resource_a_peer_holds_answers_null()
    {
        await using var rig = new Rig();
        rig.Caller.Script(LeaseTargets.Acquire, _ => new LeaseAcquireResponse(null, 0));

        var lease = await rig.Ownership.TryAcquireAsync("resource-1");

        lease.Should().BeNull();
        rig.Ownership.Owns("resource-1").Should().BeFalse();
    }

    [Fact]
    public async Task A_refused_acquire_reaches_the_plugin_as_an_exception_that_names_the_limit()
    {
        await using var rig = new Rig();
        rig.Caller.Script(
            LeaseTargets.Acquire,
            _ => throw new PoolCallException(LeaseFaultCodes.LeaseLimit, "The instance holds 256 connection leases, the most one instance may hold."));

        var acquire = () => rig.Ownership.TryAcquireAsync("resource-1");

        var failure = (await acquire.Should().ThrowAsync<HostCallFailedException>()).Which;
        failure.Code.Should().Be(LeaseFaultCodes.LeaseLimit);
        failure.Message.Should().Contain("256 connection leases");
    }

    [Fact]
    public async Task An_acquired_lease_is_owned_until_its_deadline()
    {
        await using var rig = new Rig();
        rig.AnswerAcquire("lease-1", 27_000);
        var lease = (await rig.Ownership.TryAcquireAsync("resource-1"))!;
        lease.ResourceId.Should().Be("resource-1");
        var lost = WhenCancelled(lease.Lost);

        rig.Time.Advance(TimeSpan.FromMilliseconds(26_900));

        (await lease.IsStillOwnedAsync()).Should().BeTrue();
        lost.IsCompleted.Should().BeFalse();

        rig.Time.Advance(TimeSpan.FromMilliseconds(100));

        await lost;
        (await lease.IsStillOwnedAsync()).Should().BeFalse();
        rig.Ownership.Owns("resource-1").Should().BeFalse();
    }

    [Fact]
    public async Task The_deadline_counts_from_the_moment_the_request_was_sent()
    {
        await using var rig = new Rig();
        var acquiring = rig.Ownership.TryAcquireAsync("resource-1");
        var call = await rig.Caller.WaitForCallAsync(LeaseTargets.Acquire);
        rig.Time.Advance(TimeSpan.FromSeconds(4));
        call.Answer(new LeaseAcquireResponse("lease-1", 27_000));
        var lease = (await acquiring)!;
        var lost = WhenCancelled(lease.Lost);

        rig.Time.Advance(TimeSpan.FromMilliseconds(22_900));

        (await lease.IsStillOwnedAsync()).Should().BeTrue();

        rig.Time.Advance(TimeSpan.FromMilliseconds(100));

        await lost;
        (await lease.IsStillOwnedAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task An_answer_that_arrives_after_its_validity_is_released_and_answers_no_lease()
    {
        await using var rig = new Rig();
        var acquiring = rig.Ownership.TryAcquireAsync("resource-1");
        var call = await rig.Caller.WaitForCallAsync(LeaseTargets.Acquire);
        rig.Time.Advance(TimeSpan.FromSeconds(28));

        call.Answer(new LeaseAcquireResponse("lease-1", 27_000));

        (await acquiring).Should().BeNull();
        var release = await rig.Caller.WaitForCallAsync(LeaseTargets.Release);
        release.Request.Should().Be(new LeaseReleaseRequest(rig.InstanceId, "lease-1"));
        rig.Ownership.Owns("resource-1").Should().BeFalse();
    }

    [Fact]
    public async Task A_loss_notice_that_overtakes_the_acquire_answer_loses_that_lease()
    {
        await using var rig = new Rig();
        var acquiring = rig.Ownership.TryAcquireAsync("resource-1");
        var call = await rig.Caller.WaitForCallAsync(LeaseTargets.Acquire);

        rig.Ownership.Lose(["lease-1"]);
        call.Answer(new LeaseAcquireResponse("lease-1", 27_000));

        (await acquiring).Should().BeNull();
        var release = await rig.Caller.WaitForCallAsync(LeaseTargets.Release);
        release.Request.Should().Be(new LeaseReleaseRequest(rig.InstanceId, "lease-1"));
        rig.Ownership.Owns("resource-1").Should().BeFalse();
    }

    [Fact]
    public async Task A_loss_notice_for_an_unknown_lease_with_no_acquire_in_flight_is_forgotten()
    {
        await using var rig = new Rig();
        rig.AnswerAcquire("lease-1", 27_000);

        rig.Ownership.Lose(["lease-1"]);
        var lease = await rig.Ownership.TryAcquireAsync("resource-1");

        lease.Should().NotBeNull();
        rig.Ownership.Owns("resource-1").Should().BeTrue();
    }

    [Fact]
    public async Task A_loss_notice_recorded_during_one_acquire_is_forgotten_when_no_acquire_is_in_flight()
    {
        await using var rig = new Rig();
        var first = rig.Ownership.TryAcquireAsync("resource-1");
        var call = await rig.Caller.WaitForCallAsync(LeaseTargets.Acquire);
        rig.Ownership.Lose(["lease-1"]);
        call.Answer(new LeaseAcquireResponse(null, 0));
        (await first).Should().BeNull();
        rig.AnswerAcquire("lease-1", 27_000);

        var lease = await rig.Ownership.TryAcquireAsync("resource-2");

        lease.Should().NotBeNull();
        rig.Ownership.Owns("resource-2").Should().BeTrue();
    }

    [Fact]
    public async Task A_check_moves_the_deadline_of_a_listed_lease()
    {
        await using var rig = new Rig();
        rig.AnswerAcquire("lease-1", 27_000);
        var lease = (await rig.Ownership.TryAcquireAsync("resource-1"))!;
        var checks = 0;
        rig.Caller.Script(LeaseTargets.Check, _ => Interlocked.Increment(ref checks) == 1 ? new LeaseCheckResponse([new LeaseValidity("lease-1", 27_000)]) : null);
        var lost = WhenCancelled(lease.Lost);

        rig.Time.Advance(TimeSpan.FromSeconds(5));
        await rig.Caller.WaitForCallAsync(LeaseTargets.Check, 1);
        rig.Time.Advance(TimeSpan.FromSeconds(5));
        await rig.Caller.WaitForCallAsync(LeaseTargets.Check, 2);
        rig.Time.Advance(TimeSpan.FromMilliseconds(21_900));

        (await lease.IsStillOwnedAsync()).Should().BeTrue();
        var request = rig.Caller.CallsTo(LeaseTargets.Check)[0].RequestAs<LeaseCheckRequest>();
        request.InstanceId.Should().Be(rig.InstanceId);
        request.LeaseIds.Should().Equal("lease-1");
        rig.Caller.CallsTo(LeaseTargets.Check)[0].Options.Deadline.Should().Be(PoolLeaseLimits.CheckDeadline);

        rig.Time.Advance(TimeSpan.FromMilliseconds(100));

        await lost;
        (await lease.IsStillOwnedAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_lease_a_check_leaves_out_is_lost()
    {
        await using var rig = new Rig();
        rig.AnswerAcquire("lease-1", 27_000);
        var lease = (await rig.Ownership.TryAcquireAsync("resource-1"))!;
        rig.Caller.Script(LeaseTargets.Check, _ => new LeaseCheckResponse([]));
        var lost = WhenCancelled(lease.Lost);

        rig.Time.Advance(TimeSpan.FromSeconds(5));

        await lost;
        (await lease.IsStillOwnedAsync()).Should().BeFalse();
        rig.Ownership.Owns("resource-1").Should().BeFalse();
    }

    [Fact]
    public async Task A_failed_check_changes_nothing_and_the_deadline_still_ends_the_lease()
    {
        await using var rig = new Rig();
        rig.AnswerAcquire("lease-1", 27_000);
        var lease = (await rig.Ownership.TryAcquireAsync("resource-1"))!;
        rig.Caller.Script(LeaseTargets.Check, _ => throw new PoolCallException(HostFaultCodes.HostFailed, "The backend failed."));
        var lost = WhenCancelled(lease.Lost);

        rig.Time.Advance(TimeSpan.FromSeconds(5));
        await rig.Caller.WaitForCallAsync(LeaseTargets.Check, 1);
        rig.Time.Advance(TimeSpan.FromSeconds(5));
        await rig.Caller.WaitForCallAsync(LeaseTargets.Check, 2);

        (await lease.IsStillOwnedAsync()).Should().BeTrue();
        lost.IsCompleted.Should().BeFalse();

        rig.Time.Advance(TimeSpan.FromMilliseconds(16_900));
        (await lease.IsStillOwnedAsync()).Should().BeTrue();
        rig.Time.Advance(TimeSpan.FromMilliseconds(100));

        await lost;
        (await lease.IsStillOwnedAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_check_refused_instance_unknown_loses_every_lease()
    {
        await using var rig = new Rig();
        var next = 0;
        rig.Caller.Script(LeaseTargets.Acquire, _ => new LeaseAcquireResponse($"lease-{Interlocked.Increment(ref next)}", 27_000));
        var first = (await rig.Ownership.TryAcquireAsync("resource-1"))!;
        var second = (await rig.Ownership.TryAcquireAsync("resource-2"))!;
        rig.Caller.Script(LeaseTargets.Check, _ => throw new PoolCallException(PluginCallCodes.InstanceUnknown, "The instance is not bound."));

        rig.Time.Advance(TimeSpan.FromSeconds(5));

        await Task.WhenAll(WhenCancelled(first.Lost), WhenCancelled(second.Lost));
        (await first.IsStillOwnedAsync()).Should().BeFalse();
        (await second.IsStillOwnedAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task No_check_is_sent_while_the_instance_holds_no_lease()
    {
        await using var rig = new Rig();
        rig.AnswerAcquire("lease-1", 27_000);

        rig.Time.Advance(TimeSpan.FromSeconds(30));
        var lease = (await rig.Ownership.TryAcquireAsync("resource-1"))!;
        await lease.DisposeAsync();
        rig.Time.Advance(TimeSpan.FromSeconds(30));

        rig.Caller.CallsTo(LeaseTargets.Check).Should().BeEmpty();
    }

    [Fact]
    public async Task A_loss_notice_loses_the_named_leases_and_no_others()
    {
        await using var rig = new Rig();
        var next = 0;
        rig.Caller.Script(LeaseTargets.Acquire, _ => new LeaseAcquireResponse($"lease-{Interlocked.Increment(ref next)}", 27_000));
        var first = (await rig.Ownership.TryAcquireAsync("resource-1"))!;
        var second = (await rig.Ownership.TryAcquireAsync("resource-2"))!;

        rig.Ownership.Lose(["lease-1", "lease-unknown"]);

        (await first.IsStillOwnedAsync()).Should().BeFalse();
        await WhenCancelled(first.Lost);
        (await second.IsStillOwnedAsync()).Should().BeTrue();
        second.Lost.IsCancellationRequested.Should().BeFalse();
        rig.Ownership.Owns("resource-1").Should().BeFalse();
        rig.Ownership.Owns("resource-2").Should().BeTrue();
    }

    [Fact]
    public async Task Disposing_a_lease_cancels_lost_and_releases_it_in_the_backend()
    {
        await using var rig = new Rig();
        rig.AnswerAcquire("lease-1", 27_000);
        var lease = (await rig.Ownership.TryAcquireAsync("resource-1"))!;

        await lease.DisposeAsync();

        await WhenCancelled(lease.Lost);
        (await lease.IsStillOwnedAsync()).Should().BeFalse();
        var release = rig.Caller.CallsTo(LeaseTargets.Release).Should().ContainSingle().Subject;
        release.Request.Should().Be(new LeaseReleaseRequest(rig.InstanceId, "lease-1"));
        release.Options.Should().Be(new PoolCallOptions(PoolHostServices.CallDeadline, null, rig.InstanceId.ToString("N")));
    }

    [Fact]
    public async Task A_lease_the_backend_lost_is_still_released_when_the_plugin_disposes_it()
    {
        await using var rig = new Rig();
        rig.AnswerAcquire("lease-1", 27_000);
        var lease = (await rig.Ownership.TryAcquireAsync("resource-1"))!;
        rig.Ownership.Lose(["lease-1"]);

        await lease.DisposeAsync();

        rig.Caller.CallsTo(LeaseTargets.Release).Should().ContainSingle();
    }

    [Fact]
    public async Task A_release_that_fails_is_swallowed()
    {
        await using var rig = new Rig();
        rig.AnswerAcquire("lease-1", 27_000);
        var lease = (await rig.Ownership.TryAcquireAsync("resource-1"))!;
        rig.Caller.Script(LeaseTargets.Release, _ => throw new PoolCallException(PoolCallCodes.SessionEnded, "The session has ended."));

        var dispose = async () => await lease.DisposeAsync();

        await dispose.Should().NotThrowAsync();
        rig.Caller.CallsTo(LeaseTargets.Release).Should().ContainSingle();
    }

    [Fact]
    public async Task Disposing_twice_releases_once()
    {
        await using var rig = new Rig();
        rig.AnswerAcquire("lease-1", 27_000);
        var lease = (await rig.Ownership.TryAcquireAsync("resource-1"))!;

        await lease.DisposeAsync();
        await lease.DisposeAsync();

        rig.Caller.CallsTo(LeaseTargets.Release).Should().ContainSingle();
    }

    [Fact]
    public async Task A_callback_that_throws_on_lost_does_not_keep_another_lease_owned()
    {
        await using var rig = new Rig();
        var next = 0;
        rig.Caller.Script(LeaseTargets.Acquire, _ => new LeaseAcquireResponse($"lease-{Interlocked.Increment(ref next)}", 27_000));
        var first = (await rig.Ownership.TryAcquireAsync("resource-1"))!;
        var second = (await rig.Ownership.TryAcquireAsync("resource-2"))!;
        first.Lost.Register(() => throw new InvalidOperationException("the plugin callback failed"));

        rig.Ownership.Lose(["lease-1", "lease-2"]);

        (await second.IsStillOwnedAsync()).Should().BeFalse();
        await WhenCancelled(second.Lost);
        await rig.Logs.WaitForAsync(entry => entry.Level == LogLevel.Warning && entry.Exception is not null);
    }

    [Fact]
    public async Task A_callback_on_lost_that_blocks_does_not_hold_the_plugin_lease_lost_answer()
    {
        await using var rig = new Rig();
        rig.AnswerAcquire("lease-1", 27_000);
        var lease = (await rig.Ownership.TryAcquireAsync("resource-1"))!;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        lease.Lost.Register(() =>
        {
            entered.Set();
            release.Wait(Guard);
        });

        try
        {
            var losing = Task.Run(() => rig.Ownership.Lose(["lease-1"]));
            await losing.WaitAsync(TimeSpan.FromSeconds(30));

            (await lease.IsStillOwnedAsync()).Should().BeFalse();
            (await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(30)))).Should().BeTrue("the callback should run on another thread");
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task Disposing_the_ownership_loses_every_lease_and_sends_nothing()
    {
        var rig = new Rig();
        var next = 0;
        rig.Caller.Script(LeaseTargets.Acquire, _ => new LeaseAcquireResponse($"lease-{Interlocked.Increment(ref next)}", 27_000));
        var first = (await rig.Ownership.TryAcquireAsync("resource-1"))!;
        var second = (await rig.Ownership.TryAcquireAsync("resource-2"))!;
        var before = rig.Caller.Calls.Count;

        await rig.Ownership.DisposeAsync();
        await first.DisposeAsync();

        await Task.WhenAll(WhenCancelled(first.Lost), WhenCancelled(second.Lost));
        (await second.IsStillOwnedAsync()).Should().BeFalse();
        rig.Caller.Calls.Should().HaveCount(before);
        await rig.DisposeAsync();
    }

    [Fact]
    public async Task The_facade_is_carried_only_when_the_backend_granted_it()
    {
        var caller = new ScriptedPoolCaller();
        var logs = new RecordingLoggerFactory();
        var granted = new CreateInstanceRequest(Guid.NewGuid(), "type", "path", new Dictionary<string, string>(), "replica", [], true, [], 0, [HostFacades.ConnectionOwnership]);
        var withheld = granted with { Facades = [] };
        await using var granting = new PoolHostServices(granted, caller, TimeProvider.System, logs);
        await using var without = new PoolHostServices(withheld, caller, TimeProvider.System, logs);

        var ownership = ((IPluginHostServices)granting).TryGet<IPluginConnectionOwnership>();

        ownership.Should().NotBeNull();
        ownership!.IsMultiReplica.Should().BeTrue();
        ((IPluginHostServices)without).TryGet<IPluginConnectionOwnership>().Should().BeNull();
    }

    private static async Task WhenCancelled(CancellationToken token)
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = token.Register(() => signal.TrySetResult());
        await signal.Task.WaitAsync(Guard);
    }

    private sealed class Rig : IAsyncDisposable
    {
        public Rig()
        {
            Ownership = new PoolConnectionOwnership(InstanceId, new HostCalls(InstanceId, Caller), Time, Logs.CreateLogger("ownership"));
            Caller.Script(LeaseTargets.Release, _ => new PoolEmpty());
        }

        public Guid InstanceId { get; } = Guid.NewGuid();

        public ScriptedPoolCaller Caller { get; } = new();

        public FakeTimeProvider Time { get; } = new();

        public RecordingLoggerFactory Logs { get; } = new();

        public PoolConnectionOwnership Ownership { get; }

        public void AnswerAcquire(string leaseId, int validForMs) =>
            Caller.Script(LeaseTargets.Acquire, _ => new LeaseAcquireResponse(leaseId, validForMs));

        public ValueTask DisposeAsync() => Ownership.DisposeAsync();
    }
}
