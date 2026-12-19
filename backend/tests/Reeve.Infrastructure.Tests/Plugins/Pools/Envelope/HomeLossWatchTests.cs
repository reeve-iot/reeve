using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Envelope;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;

public sealed class HomeLossWatchTests
{
    private const string Target = "host.test";

    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    private readonly FakeTimeProvider clock = new();
    private readonly BindingHomes homes = new();
    private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly FixedObservers observers;
    private readonly ObserverHostCaller caller;
    private readonly RecordedLog<HomeLossWatch> log = new();
    private readonly HomeLossWatch watch;

    public HomeLossWatchTests()
    {
        observers = new FixedObservers(new ScriptedObserver(async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return new CallResult.Ok(Encoding.UTF8.GetBytes("{}"));
        }));
        caller = new ObserverHostCaller(observers, homes, clock);
        watch = new HomeLossWatch(observers, homes, clock, log);
    }

    [Fact]
    public async Task A_call_without_a_deadline_to_a_home_that_left_the_registry_is_cut_and_says_that_its_outcome_is_not_known()
    {
        var binding = Guid.NewGuid();
        homes.Remember(binding, "replica-a");
        observers.Live = ["replica-a", "replica-b"];
        await watch.SettleAsync(CancellationToken.None);
        var call = Send(binding, deadline: null);
        await entered.Task.WaitAsync(Guard);

        observers.Live = ["replica-b"];
        await watch.SettleAsync(CancellationToken.None);

        (await ((Func<Task>)(() => call.WaitAsync(Guard))).Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
    }

    [Fact]
    public async Task A_home_that_registers_again_under_the_same_id_with_another_incarnation_is_lost_at_once_and_the_new_incarnation_is_not()
    {
        var old = Guid.NewGuid();
        homes.Remember(old, "replica-a", "incarnation-1");
        observers.Live = ["replica-a"];
        observers.Incarnations = new Dictionary<string, string> { ["replica-a"] = "incarnation-1" };
        await watch.SettleAsync(CancellationToken.None);
        var oldLoss = homes.LostOf("replica-a", "incarnation-1");
        oldLoss.IsCancellationRequested.Should().BeFalse();

        observers.Incarnations = new Dictionary<string, string> { ["replica-a"] = "incarnation-2" };
        await watch.SettleAsync(CancellationToken.None);
        var restarted = Guid.NewGuid();
        homes.Remember(restarted, "replica-a", "incarnation-2");
        await watch.SettleAsync(CancellationToken.None);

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
    public async Task A_call_with_a_deadline_is_left_to_its_deadline_when_its_home_leaves()
    {
        var binding = Guid.NewGuid();
        homes.Remember(binding, "replica-a");
        observers.Live = ["replica-a"];
        await watch.SettleAsync(CancellationToken.None);
        var call = Send(binding, deadline: TimeSpan.FromSeconds(5));
        await entered.Task.WaitAsync(Guard);

        observers.Live = [];
        await watch.SettleAsync(CancellationToken.None);

        call.IsCompleted.Should().BeFalse();
        clock.Advance(TimeSpan.FromSeconds(6));
        (await ((Func<Task>)(() => call.WaitAsync(Guard))).Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
    }

    [Fact]
    public async Task A_home_that_was_marked_lost_serves_a_binding_it_answered_a_spec_for_without_waiting_for_the_next_settle()
    {
        var old = Guid.NewGuid();
        homes.Remember(old, "replica-a");
        observers.Live = [];
        await watch.SettleAsync(CancellationToken.None);
        var fresh = Guid.NewGuid();
        homes.Remember(fresh, "replica-a");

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
        await watch.SettleAsync(CancellationToken.None);
        var call = Send(binding, deadline: null);
        await entered.Task.WaitAsync(Guard);

        observers.Live = null;
        await watch.SettleAsync(CancellationToken.None);

        call.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task A_registry_that_cannot_be_read_is_logged_once_when_it_starts_failing_and_once_when_it_recovers()
    {
        observers.Unreadable = true;
        await watch.SettleAsync(CancellationToken.None);
        await watch.SettleAsync(CancellationToken.None);
        observers.Unreadable = false;
        await watch.SettleAsync(CancellationToken.None);
        await watch.SettleAsync(CancellationToken.None);

        log.Entries.Select(entry => entry.Level).Should().Equal(Microsoft.Extensions.Logging.LogLevel.Warning, Microsoft.Extensions.Logging.LogLevel.Information);
    }

    [Fact]
    public async Task A_registry_that_cannot_be_read_leaves_every_home_as_it_was()
    {
        var binding = Guid.NewGuid();
        homes.Remember(binding, "replica-a");
        observers.Live = ["replica-a"];
        await watch.SettleAsync(CancellationToken.None);
        var call = Send(binding, deadline: null);
        await entered.Task.WaitAsync(Guard);

        observers.Unreadable = true;
        await watch.SettleAsync(CancellationToken.None);

        call.IsCompleted.Should().BeFalse();
    }

    private Task Send(Guid binding, TimeSpan? deadline) =>
        caller.CallAsync(Target, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Deadline: deadline, Route: new PoolRoute.Binding(binding)), CancellationToken.None);
}
