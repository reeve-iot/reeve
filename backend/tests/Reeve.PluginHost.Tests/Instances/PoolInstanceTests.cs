using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Loading;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.PluginHost.Tests.Instances;

public sealed class PoolInstanceTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task Dispose_unloads_the_load_context_when_the_host_services_fail_to_dispose()
    {
        var context = new PoolPluginLoadContext(PoolFixtureAssemblies.PathOf("PluginForPool"), "pool-instance-test");
        var unloaded = false;
        context.Unloading += _ => unloaded = true;
        var slot = new PoolInstanceSlot(Guid.NewGuid(), _ => { });
        var instance = new PoolInstance(slot.InstanceId, new StubPlugin(), context, new FailingServices(), slot, _ => { });
        slot.Publish(instance);
        var call = slot.ContinueDispose();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => instance.DisposeAsync(call, TimeProvider.System, Timeout.InfiniteTimeSpan, NullLogger.Instance, CancellationToken.None));

        failure.Message.Should().Be("services refused");
        unloaded.Should().BeTrue();
    }

    [Fact]
    public async Task A_slot_whose_last_call_ends_after_the_dispose_began_is_ending_until_that_call_ends_and_gone_after()
    {
        var context = new PoolPluginLoadContext(PoolFixtureAssemblies.PathOf("PluginForPool"), "pool-slot-test");
        var slot = new PoolInstanceSlot(Guid.NewGuid(), _ => { });
        var instance = new PoolInstance(slot.InstanceId, new StubPlugin(), context, new QuietServices(), slot, _ => { });
        slot.Publish(instance);
        var running = slot.BeginCall(LifecycleKind.Start);
        var presenceBefore = slot.Presence;

        var ticket = slot.BeginDispose()!;
        var presenceWhileDeferred = slot.Presence;
        await instance.DisposeAsync(slot.ContinueDispose(), TimeProvider.System, Timeout.InfiniteTimeSpan, NullLogger.Instance, CancellationToken.None);
        slot.Retire();
        var presenceWhileDraining = slot.Presence;
        running.Attach(Task.CompletedTask);
        await running.Ended.WaitAsync(HangGuard);

        ticket.IsDeferred.Should().BeTrue();
        presenceBefore.Should().Be(PoolInstanceSlot.SlotPresence.Present);
        presenceWhileDeferred.Should().Be(PoolInstanceSlot.SlotPresence.Ending);
        presenceWhileDraining.Should().Be(PoolInstanceSlot.SlotPresence.Ending);
        slot.Presence.Should().Be(PoolInstanceSlot.SlotPresence.Gone);
    }

    private sealed class QuietServices : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FailingServices : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => throw new InvalidOperationException("services refused");
    }

    private sealed class StubPlugin : IReevePlugin
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
