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
        watch = new HomeLossWatch(observers, homes, clock);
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
    public async Task A_binding_whose_home_left_answers_that_it_is_not_open_without_asking_the_registry_again_and_a_home_that_registers_again_serves_new_calls()
    {
        var binding = Guid.NewGuid();
        homes.Remember(binding, "replica-a");
        observers.Live = [];
        await watch.SettleAsync(CancellationToken.None);

        var refused = Send(binding, deadline: TimeSpan.FromSeconds(5));
        (await ((Func<Task>)(() => refused.WaitAsync(Guard))).Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        observers.Homes.Should().BeEmpty();

        observers.Live = ["replica-a"];
        await watch.SettleAsync(CancellationToken.None);
        var served = Send(binding, deadline: null);
        await entered.Task.WaitAsync(Guard);

        served.IsCompleted.Should().BeFalse();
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
