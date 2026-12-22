using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;

public sealed class HomeLossTests : IDisposable
{
    private const string Target = "host.test";

    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    private readonly FakeTimeProvider clock = new();
    private readonly BindingHomes homes = new();
    private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly FixedObservers observers;
    private readonly ObserverHostCaller caller;
    private readonly RecordedLog<HostReplicas> log = new();
    private readonly HostReplicas watch;
    private readonly ScriptedObserver home;

    public HomeLossTests()
    {
        home = new ScriptedObserver(async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return new CallResult.Ok(Encoding.UTF8.GetBytes("{}"));
        });
        observers = new FixedObservers(home);
        watch = new HostReplicas(observers, homes, clock, log);
        caller = new ObserverHostCaller(watch, homes, clock, "silo-test");
    }

    public void Dispose() => watch.Dispose();

    [Fact]
    public async Task A_call_without_a_deadline_to_a_home_that_left_the_registry_is_cut_and_says_that_its_outcome_is_not_known()
    {
        var binding = Guid.NewGuid();
        homes.Remember(binding, "replica-a");
        observers.Live = ["replica-a", "replica-b"];
        await watch.ReadAsync(CancellationToken.None);
        var call = Send(binding, deadline: null);
        await entered.Task.WaitAsync(Guard);

        observers.Live = ["replica-b"];
        await watch.ReadAsync(CancellationToken.None);
        homes.LostOfBinding(binding).IsCancellationRequested.Should().BeTrue();

        (await ((Func<Task>)(() => call.WaitAsync(Guard))).Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
    }

    [Fact]
    public async Task A_home_that_registers_again_under_the_same_id_with_another_incarnation_is_lost_at_once_and_the_new_incarnation_is_not()
    {
        var old = Guid.NewGuid();
        homes.Remember(old, "replica-a", "incarnation-1");
        observers.Live = ["replica-a"];
        observers.Incarnations = new Dictionary<string, string> { ["replica-a"] = "incarnation-1" };
        await watch.ReadAsync(CancellationToken.None);
        var oldLoss = homes.LostOf("replica-a", "incarnation-1");
        oldLoss.IsCancellationRequested.Should().BeFalse();

        observers.Incarnations = new Dictionary<string, string> { ["replica-a"] = "incarnation-2" };
        await watch.ReadAsync(CancellationToken.None);
        var restarted = Guid.NewGuid();
        homes.Remember(restarted, "replica-a", "incarnation-2");
        await watch.ReadAsync(CancellationToken.None);

        oldLoss.IsCancellationRequested.Should().BeTrue("the process that opened the scope is gone although its replica id is registered");
        homes.LostOfBinding(restarted).IsCancellationRequested.Should().BeFalse();
        homes.HomeOf(old).Should().Be("replica-a", "routing keeps the replica id");
    }

    [Fact]
    public async Task A_refusal_of_a_binding_that_was_never_remembered_or_was_forgotten_leaves_nothing_behind()
    {
        var never = Guid.NewGuid();
        var forgotten = Guid.NewGuid();
        homes.Remember(forgotten, "replica-a");
        homes.Forget(forgotten);

        homes.Refused(never);
        homes.Refused(forgotten);

        homes.RefusedOf(never).IsCancellationRequested.Should().BeFalse();
        homes.RefusedOf(forgotten).IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task A_call_with_a_deadline_to_a_home_that_leaves_is_cut_at_once_and_says_that_its_outcome_is_not_known()
    {
        var binding = Guid.NewGuid();
        homes.Remember(binding, "replica-a");
        observers.Live = ["replica-a"];
        await watch.ReadAsync(CancellationToken.None);
        var call = Send(binding, deadline: TimeSpan.FromMinutes(30));
        await entered.Task.WaitAsync(Guard);

        observers.Live = [];
        await watch.ReadAsync(CancellationToken.None);
        homes.LostOfBinding(binding).IsCancellationRequested.Should().BeTrue();

        (await ((Func<Task>)(() => call.WaitAsync(Guard))).Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
    }

    [Fact]
    public async Task A_call_that_starts_after_its_home_was_marked_lost_is_not_sent_and_says_that_the_session_ended()
    {
        var binding = Guid.NewGuid();
        homes.Remember(binding, "replica-a");
        observers.Live = [];
        await watch.ReadAsync(CancellationToken.None);
        homes.LostOfBinding(binding).IsCancellationRequested.Should().BeTrue();

        var call = Send(binding, deadline: TimeSpan.FromMinutes(30));

        (await ((Func<Task>)(() => call.WaitAsync(Guard))).Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        home.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_lane_held_by_a_call_to_a_home_that_leaves_is_free_for_the_call_behind_it_within_the_same_pass()
    {
        var binding = Guid.NewGuid();
        homes.Remember(binding, "replica-a");
        observers.Live = ["replica-a"];
        await watch.ReadAsync(CancellationToken.None);
        var first = Send(binding, deadline: TimeSpan.FromMinutes(30), lane: "lane");
        await entered.Task.WaitAsync(Guard);
        var behind = Send(binding, deadline: TimeSpan.FromMinutes(30), lane: "lane");

        observers.Live = [];
        await watch.ReadAsync(CancellationToken.None);
        homes.LostOfBinding(binding).IsCancellationRequested.Should().BeTrue();

        await ((Func<Task>)(() => first.WaitAsync(Guard))).Should().ThrowAsync<PoolCallException>();
        (await ((Func<Task>)(() => behind.WaitAsync(Guard))).Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
    }

    [Fact]
    public async Task A_call_to_a_replica_that_is_lost_but_still_listed_is_not_sent_and_says_so()
    {
        observers.Live = ["replica-a"];
        await watch.ReadAsync(CancellationToken.None);
        var listed = watch.Find("replica-a")!;
        homes.LostOf(listed.ReplicaId, listed.Incarnation);
        homes.Settle(new LiveReplicas(true, []));

        var call = caller.CallAsync(
            Target, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty,
            new PoolCallOptions(Deadline: TimeSpan.FromMinutes(30), Route: new PoolRoute.Replica("replica-a")), CancellationToken.None);

        (await ((Func<Task>)(() => call.WaitAsync(Guard))).Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        entered.Task.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task A_lane_is_free_after_a_loss_although_the_home_never_acknowledges_the_cut()
    {
        var silent = new TaskCompletionSource<CallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var deaf = new FixedObservers(new ScriptedObserver((_, _) =>
        {
            entered.TrySetResult();
            return silent.Task;
        }));
        using var deafWatch = new HostReplicas(deaf, homes, clock, log);
        var deafCaller = new ObserverHostCaller(deafWatch, homes, clock, "silo-test");
        var binding = Guid.NewGuid();
        homes.Remember(binding, "replica-a");
        deaf.Live = ["replica-a"];
        await deafWatch.ReadAsync(CancellationToken.None);
        var options = new PoolCallOptions(Deadline: TimeSpan.FromMinutes(30), Lane: "lane", Route: new PoolRoute.Binding(binding));
        var first = deafCaller.CallAsync(Target, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty, options, CancellationToken.None);
        await entered.Task.WaitAsync(Guard);
        var behind = deafCaller.CallAsync(Target, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty, options, CancellationToken.None);

        deaf.Live = [];
        await deafWatch.ReadAsync(CancellationToken.None);
        homes.LostOfBinding(binding).IsCancellationRequested.Should().BeTrue();

        (await ((Func<Task>)(() => first.WaitAsync(Guard))).Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        (await ((Func<Task>)(() => behind.WaitAsync(Guard))).Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        silent.TrySetResult(new CallResult.Ok(Encoding.UTF8.GetBytes("{}")));
    }

    [Fact]
    public async Task A_gate_slot_held_by_a_call_to_a_home_that_leaves_is_free_for_the_next_call_of_the_gate()
    {
        var binding = Guid.NewGuid();
        homes.Remember(binding, "replica-a");
        observers.Live = ["replica-a"];
        await watch.ReadAsync(CancellationToken.None);
        using var gate = new GatedPoolCaller(caller, clock, maxOutstanding: 1);
        var options = new PoolCallOptions(Deadline: TimeSpan.FromMinutes(30), Route: new PoolRoute.Binding(binding));
        var first = gate.CallAsync(Target, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty, options, CancellationToken.None);
        await entered.Task.WaitAsync(Guard);
        var waiting = gate.CallAsync(Target, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty, options, CancellationToken.None);
        gate.Queued.Should().Be(1);

        observers.Live = [];
        await watch.ReadAsync(CancellationToken.None);
        homes.LostOfBinding(binding).IsCancellationRequested.Should().BeTrue();

        await ((Func<Task>)(() => first.WaitAsync(Guard))).Should().ThrowAsync<PoolCallException>();
        (await ((Func<Task>)(() => waiting.WaitAsync(Guard))).Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        gate.Queued.Should().Be(0);
        gate.TrackedOwners.Should().Be(0);
    }

    [Fact]
    public async Task A_call_to_a_home_that_stays_live_is_not_cut_by_a_pass_that_finds_it_live()
    {
        var binding = Guid.NewGuid();
        homes.Remember(binding, "replica-a");
        observers.Live = ["replica-a"];
        await watch.ReadAsync(CancellationToken.None);
        var call = Send(binding, deadline: TimeSpan.FromMinutes(30));
        await entered.Task.WaitAsync(Guard);

        await watch.ReadAsync(CancellationToken.None);
        await watch.ReadAsync(CancellationToken.None);

        call.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task The_watch_runs_a_pass_on_every_tick_and_not_only_on_the_first()
    {
        var binding = Guid.NewGuid();
        homes.Remember(binding, "replica-a");
        observers.Live = ["replica-a"];
        watch.Start();
        (await observers.Passes.WaitAsync(Guard)).Should().BeTrue();
        var call = Send(binding, deadline: TimeSpan.FromMinutes(30));
        await entered.Task.WaitAsync(Guard);

        await TickAsync();
        observers.Live = [];
        await TickAsync();

        (await ((Func<Task>)(() => call.WaitAsync(Guard))).Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
    }

    [Fact]
    public async Task A_home_that_was_marked_lost_serves_a_scope_it_opened_after_it_registered_again_without_waiting_for_the_next_read()
    {
        var old = Guid.NewGuid();
        homes.Remember(old, "replica-a");
        observers.Live = [];
        await watch.ReadAsync(CancellationToken.None);
        homes.LostOfBinding(old).IsCancellationRequested.Should().BeTrue();
        var fresh = Guid.NewGuid();
        homes.Remember(fresh, "replica-a");
        observers.Live = ["replica-a"];

        var served = Send(fresh, deadline: null);
        await entered.Task.WaitAsync(Guard);

        served.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task A_registry_that_does_not_know_yet_who_is_live_leaves_every_home_as_it_was()
    {
        var binding = Guid.NewGuid();
        homes.Remember(binding, "replica-a");
        observers.Live = ["replica-a"];
        await watch.ReadAsync(CancellationToken.None);
        var call = Send(binding, deadline: null);
        await entered.Task.WaitAsync(Guard);

        observers.Live = null;
        await watch.ReadAsync(CancellationToken.None);

        call.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task A_registry_that_cannot_be_read_is_logged_once_when_it_starts_failing_and_once_when_it_recovers()
    {
        observers.Unreadable = true;
        await watch.ReadAsync(CancellationToken.None);
        await watch.ReadAsync(CancellationToken.None);
        observers.Unreadable = false;
        await watch.ReadAsync(CancellationToken.None);
        await watch.ReadAsync(CancellationToken.None);

        log.Entries.Select(entry => entry.Level).Should().Equal(Microsoft.Extensions.Logging.LogLevel.Warning, Microsoft.Extensions.Logging.LogLevel.Information);
    }

    [Fact]
    public async Task A_registry_that_cannot_be_read_leaves_every_home_as_it_was()
    {
        var binding = Guid.NewGuid();
        homes.Remember(binding, "replica-a");
        observers.Live = ["replica-a"];
        await watch.ReadAsync(CancellationToken.None);
        var call = Send(binding, deadline: null);
        await entered.Task.WaitAsync(Guard);

        observers.Unreadable = true;
        await watch.ReadAsync(CancellationToken.None);

        call.IsCompleted.Should().BeFalse();
    }

    private Task Send(Guid binding, TimeSpan? deadline, string? lane = null) =>
        caller.CallAsync(Target, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Deadline: deadline, Lane: lane, Route: new PoolRoute.Binding(binding)), CancellationToken.None);

    private async Task TickAsync()
    {
        while (observers.Passes.Wait(0))
        {
        }

        clock.Advance(HostReplicas.ReadInterval);
        (await observers.Passes.WaitAsync(Guard)).Should().BeTrue();
    }
}
