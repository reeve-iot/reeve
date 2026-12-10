using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Tests.Facade;

public sealed class PoolConnectionOwnershipTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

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
        (call.Options with { Binding = null }).Should().Be(new PoolCallOptions(PoolDeadlines.Call, null, PoolOwners.Instance(rig.InstanceId)));
    }

    [Fact]
    public async Task An_acquire_before_the_instance_is_published_is_refused_without_a_call()
    {
        var instanceId = Guid.NewGuid();
        var caller = new ScriptedPoolCaller();
        await using var ownership = new PoolConnectionOwnership(
            instanceId, new HostCalls(TestIdentity.Of(instanceId, Guid.NewGuid()), caller), new FakeTimeProvider(), new RecordingLoggerFactory().CreateLogger("ownership"), ready: false);

        var acquire = () => ownership.TryAcquireAsync("resource-1").WaitAsync(Guard);

        await acquire.Should().ThrowAsync<InvalidOperationException>().WithMessage("*once the plugin instance has been created*");
        caller.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_stub_obtained_while_the_instance_is_being_created_refuses_until_the_instance_is_published()
    {
        var request = new CreateInstanceRequest(Guid.NewGuid(), Guid.NewGuid(), new Dictionary<string, string>(), new ScopeGrant("t", "a.dll", "sha", "r", [], true, [], 0, [HostFacades.ConnectionOwnership], null, 10_000, null));
        var caller = new ScriptedPoolCaller();
        caller.Script(LeaseTargets.Acquire, _ => new LeaseAcquireResponse("lease-1", 27_000));
        caller.Script(LeaseTargets.Release, _ => new PoolEmpty());
        var calls = new HostCalls(TestIdentity.Of(request.InstanceId, Guid.NewGuid()), caller);
        var creating = TestIdentity.Facades(request, calls, new FakeTimeProvider(), new RecordingLoggerFactory().CreateLogger("facades"));
        await using var creatingDisposal = creating.Disposing();
        var early = creating.TryGet<IPluginConnectionOwnership>()!;

        var refused = () => early.TryAcquireAsync("resource-1").WaitAsync(Guard);
        await refused.Should().ThrowAsync<InvalidOperationException>();
        caller.Calls.Should().BeEmpty();
        creating.MarkPublished();

        await using var lease = await early.TryAcquireAsync("resource-1");
        lease.Should().NotBeNull();
        var published = TestIdentity.Facades(request, calls, new FakeTimeProvider(), new RecordingLoggerFactory().CreateLogger("facades"));
        await using var publishedDisposal = published.Disposing();
        published.MarkPublished();
        await using var late = await published.TryGet<IPluginConnectionOwnership>()!.TryAcquireAsync("resource-2");
        late.Should().NotBeNull();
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
            _ => throw HostLimitRefusal.Reached(HostLimitResources.Leases, 256));

        var acquire = () => rig.Ownership.TryAcquireAsync("resource-1");

        var failure = (await acquire.Should().ThrowAsync<InvalidOperationException>()).Which;
        failure.Message.Should().Contain(HostLimitResources.Leases).And.Contain("256");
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

        await lost.WaitAsync(HangGuard);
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
        var lease = (await acquiring.WaitAsync(Guard))!;
        var lost = WhenCancelled(lease.Lost);

        rig.Time.Advance(TimeSpan.FromMilliseconds(22_900));

        (await lease.IsStillOwnedAsync()).Should().BeTrue();

        rig.Time.Advance(TimeSpan.FromMilliseconds(100));

        await lost.WaitAsync(HangGuard);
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

        (await acquiring.WaitAsync(Guard)).Should().BeNull();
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

        (await acquiring.WaitAsync(Guard)).Should().BeNull();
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
        (await first.WaitAsync(Guard)).Should().BeNull();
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
        rig.Caller.CallsTo(LeaseTargets.Check)[0].Options.Deadline.Should().Be(PoolDeadlines.LeaseCheck);

        rig.Time.Advance(TimeSpan.FromMilliseconds(100));

        await lost.WaitAsync(HangGuard);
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

        await lost.WaitAsync(HangGuard);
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

        await lost.WaitAsync(HangGuard);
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
        var time = new TrackedTimeProvider();
        await using var rig = new Rig(time);
        var next = 0;
        rig.Caller.Script(LeaseTargets.Acquire, _ => new LeaseAcquireResponse($"lease-{Interlocked.Increment(ref next)}", 27_000));
        var first = (await rig.Ownership.TryAcquireAsync("resource-1"))!;
        await first.DisposeAsync();

        time.Advance(TimeSpan.FromSeconds(5));
        await time.WhenTickTimersDisposed(1);
        var second = (await rig.Ownership.TryAcquireAsync("resource-2"))!;
        rig.Caller.Script(LeaseTargets.Check, _ => new LeaseCheckResponse([new LeaseValidity("lease-2", 27_000)]));
        time.Advance(TimeSpan.FromSeconds(5));
        var check = await rig.Caller.WaitForCallAsync(LeaseTargets.Check, 1);

        rig.Caller.CallsTo(LeaseTargets.Check).Should().ContainSingle();
        check.RequestAs<LeaseCheckRequest>().LeaseIds.Should().Equal("lease-2");
        (await second.IsStillOwnedAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task A_check_answer_after_the_deadline_does_not_revive_the_lease()
    {
        var time = new TrackedTimeProvider { HoldLeaseTimers = true };
        await using var rig = new Rig(time);
        rig.AnswerAcquire("lease-1", 27_000);
        var lease = (await rig.Ownership.TryAcquireAsync("resource-1"))!;
        rig.Caller.Script(LeaseTargets.Check, _ => null);
        time.Advance(TimeSpan.FromSeconds(5));
        var check = await rig.Caller.WaitForCallAsync(LeaseTargets.Check, 1);
        time.Advance(TimeSpan.FromMilliseconds(22_001));

        check.Answer(new LeaseCheckResponse([new LeaseValidity("lease-1", 27_000)]));

        await WhenCancelled(lease.Lost);
        (await lease.IsStillOwnedAsync()).Should().BeFalse();
        rig.Ownership.Owns("resource-1").Should().BeFalse();
    }

    [Fact]
    public async Task A_check_answer_for_a_lease_that_was_lost_meanwhile_does_not_revive_it()
    {
        await using var rig = new Rig();
        rig.AnswerAcquire("lease-1", 27_000);
        var lease = (await rig.Ownership.TryAcquireAsync("resource-1"))!;
        rig.Caller.Script(LeaseTargets.Check, _ => null);
        rig.Time.Advance(TimeSpan.FromSeconds(5));
        var check = await rig.Caller.WaitForCallAsync(LeaseTargets.Check, 1);
        rig.Ownership.Lose(["lease-1"]);

        check.Answer(new LeaseCheckResponse([new LeaseValidity("lease-1", 27_000)]));

        await WhenCancelled(lease.Lost);
        (await lease.IsStillOwnedAsync()).Should().BeFalse();
        rig.Ownership.Owns("resource-1").Should().BeFalse();
    }

    [Fact]
    public async Task Owns_answers_for_the_leases_of_a_resource_that_are_still_owned()
    {
        await using var rig = new Rig();
        var next = 0;
        rig.Caller.Script(LeaseTargets.Acquire, _ => new LeaseAcquireResponse($"lease-{Interlocked.Increment(ref next)}", 27_000));
        await rig.Ownership.TryAcquireAsync("resource-1");
        await rig.Ownership.TryAcquireAsync("resource-1");

        rig.Ownership.Lose(["lease-1"]);
        var withOneOwned = rig.Ownership.Owns("resource-1");
        rig.Ownership.Lose(["lease-2"]);
        var withNoneOwned = rig.Ownership.Owns("resource-1");

        withOneOwned.Should().BeTrue();
        withNoneOwned.Should().BeFalse();
    }

    [Fact]
    public async Task An_acquire_answered_after_every_lease_was_lost_answers_null()
    {
        await using var rig = new Rig();
        rig.Caller.Script(LeaseTargets.Acquire, _ => null);
        var acquiring = rig.Ownership.TryAcquireAsync("resource-1");
        var call = await rig.Caller.WaitForCallAsync(LeaseTargets.Acquire);
        rig.Ownership.LoseAll();

        call.Answer(new LeaseAcquireResponse("lease-1", 27_000));

        (await acquiring.WaitAsync(Guard)).Should().BeNull();
        rig.Ownership.Owns("resource-1").Should().BeFalse();
        rig.Caller.CallsTo(LeaseTargets.Release).Should().BeEmpty();
    }

    [Fact]
    public async Task An_acquire_cancelled_by_the_plugin_throws_operation_canceled()
    {
        await using var rig = new Rig();
        rig.Caller.Script(LeaseTargets.Acquire, _ => null);
        using var cancellation = new CancellationTokenSource();
        var acquiring = rig.Ownership.TryAcquireAsync("resource-1", cancellation.Token);
        await rig.Caller.WaitForCallAsync(LeaseTargets.Acquire);

        await cancellation.CancelAsync();

        var outcome = async () => await acquiring.WaitAsync(Guard);
        await outcome.Should().ThrowAsync<OperationCanceledException>();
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
        (release.Options with { Binding = null }).Should().Be(new PoolCallOptions(PoolDeadlines.Call, null, PoolOwners.Instance(rig.InstanceId)));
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
    public async Task A_lost_lease_is_dropped_from_the_table_and_still_released_when_disposed()
    {
        await using var rig = new Rig();
        rig.Caller.Script(LeaseTargets.Acquire, call => new LeaseAcquireResponse("lease-" + ((LeaseAcquireRequest)call.Request).ResourceId, 27_000));
        var first = (await rig.Ownership.TryAcquireAsync("resource-1"))!;
        var second = (await rig.Ownership.TryAcquireAsync("resource-2"))!;
        var third = (await rig.Ownership.TryAcquireAsync("resource-3"))!;
        rig.Ownership.LeaseCount.Should().Be(3);

        rig.Ownership.Lose(["lease-resource-1"]);

        rig.Ownership.LeaseCount.Should().Be(2);
        await WhenCancelled(first.Lost);
        (await first.IsStillOwnedAsync()).Should().BeFalse();
        rig.Ownership.Owns("resource-1").Should().BeFalse();
        rig.Ownership.Owns("resource-2").Should().BeTrue();
        rig.Caller.CallsTo(LeaseTargets.Release).Should().BeEmpty();
        await first.DisposeAsync();
        rig.Caller.CallsTo(LeaseTargets.Release).Should().ContainSingle().Which.Request.Should().Be(new LeaseReleaseRequest(rig.InstanceId, "lease-resource-1"));

        rig.Ownership.LoseAll();

        rig.Ownership.LeaseCount.Should().Be(0);
        await Task.WhenAll(WhenCancelled(second.Lost), WhenCancelled(third.Lost));
        await second.DisposeAsync();
        rig.Caller.CallsTo(LeaseTargets.Release).Should().HaveCount(2);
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
        await using var rig = new Rig();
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
    }

    [Fact]
    public async Task The_facade_is_carried_only_when_the_backend_granted_it()
    {
        var caller = new ScriptedPoolCaller();
        var logs = new RecordingLoggerFactory();
        var granted = new CreateInstanceRequest(Guid.NewGuid(), Guid.NewGuid(), new Dictionary<string, string>(), new ScopeGrant("type", "path", "sha", "replica", [], true, [], 0, [HostFacades.ConnectionOwnership], null, 10_000, null));
        var withheld = granted.With(grant => grant with { Facades = [] });
        await using var granting = TestIdentity.Services(granted, caller, TimeProvider.System, logs);
        await using var without = TestIdentity.Services(withheld, caller, TimeProvider.System, logs);

        var ownership = ((IPluginHostServices)granting).TryGet<IPluginConnectionOwnership>();

        ownership.Should().NotBeNull();
        ownership!.IsMultiReplica.Should().BeTrue();
        ((IPluginHostServices)without).TryGet<IPluginConnectionOwnership>().Should().BeNull();
    }

    private static async Task WhenCancelled(CancellationToken token)
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = token.Register(() => signal.TrySetResult());
        await signal.Task.WaitAsync(Guard, TestContext.Current.CancellationToken);
    }

    private sealed class Rig : IAsyncDisposable
    {
        public Rig(FakeTimeProvider? time = null)
        {
            Time = time ?? new FakeTimeProvider();
            Ownership = new PoolConnectionOwnership(InstanceId, new HostCalls(TestIdentity.Of(InstanceId, Guid.NewGuid()), Caller), Time, Logs.CreateLogger("ownership"));
            Caller.Script(LeaseTargets.Release, _ => new PoolEmpty());
        }

        public Guid InstanceId { get; } = Guid.NewGuid();

        public ScriptedPoolCaller Caller { get; } = new();

        public FakeTimeProvider Time { get; }

        public RecordingLoggerFactory Logs { get; } = new();

        public PoolConnectionOwnership Ownership { get; }

        public void AnswerAcquire(string leaseId, int validForMs) =>
            Caller.Script(LeaseTargets.Acquire, _ => new LeaseAcquireResponse(leaseId, validForMs));

        public ValueTask DisposeAsync() => Ownership.DisposeAsync();
    }

    private sealed class TrackedTimeProvider : FakeTimeProvider
    {
        private readonly object gate = new();
        private readonly List<(int Count, TaskCompletionSource Signal)> waiting = [];
        private int tickTimersDisposed;

        public bool HoldLeaseTimers { get; init; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (state is PoolLease)
            {
                return HoldLeaseTimers ? new InertTimer() : base.CreateTimer(callback, state, dueTime, period);
            }

            return new TrackedTimer(base.CreateTimer(callback, state, dueTime, period), OnTickTimerDisposed);
        }

        public Task WhenTickTimersDisposed(int count)
        {
            lock (gate)
            {
                if (tickTimersDisposed >= count)
                {
                    return Task.CompletedTask;
                }

                var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waiting.Add((count, signal));
                return signal.Task.WaitAsync(Guard);
            }
        }

        private void OnTickTimerDisposed()
        {
            lock (gate)
            {
                tickTimersDisposed++;
                foreach (var entry in waiting.Where(entry => tickTimersDisposed >= entry.Count).ToList())
                {
                    waiting.Remove(entry);
                    entry.Signal.TrySetResult();
                }
            }
        }
    }

    private sealed class InertTimer : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TrackedTimer(ITimer inner, Action disposed) : ITimer
    {
        private int isDisposed;

        public bool Change(TimeSpan dueTime, TimeSpan period) => inner.Change(dueTime, period);

        public void Dispose()
        {
            inner.Dispose();
            if (Interlocked.Exchange(ref isDisposed, 1) == 0)
            {
                disposed();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            if (Interlocked.Exchange(ref isDisposed, 1) == 0)
            {
                disposed();
            }
        }
    }
}
