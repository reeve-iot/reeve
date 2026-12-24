using Reeve.PluginPackaging.Loading;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.Views;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Tests.Facade;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.PluginHost.Tests.Instances;

public sealed class PoolInstanceTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task Dispose_unloads_the_load_context_and_closes_the_host_services_when_the_plugin_fails_to_dispose()
    {
        var context = new PluginLoadContext(PoolFixtureAssemblies.PathOf("PluginForPool"), "pool-instance-test");
        var unloaded = false;
        context.Unloading += _ => unloaded = true;
        var slot = new PoolInstanceSlot(Guid.NewGuid(), _ => { });
        var services = NewServices(slot.InstanceId);
        var instance = new PoolInstance(slot.InstanceId, "stub", new StubFactory(), new FailingPlugin(), new AssemblyCode(typeof(StubFactory).Assembly, context), services, slot, new InstanceCapabilities([], new InstanceFacts(null, null, null, null)));
        slot.Publish(instance);
        var call = slot.ContinueDispose();

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => instance.DisposeAsync(call, new TeardownClock(PoolDeadlines.Teardown, TimeProvider.System), NullLogger.Instance, CancellationToken.None));

        failure.Message.Should().Contain("plugin refused");
        failure.Code.Should().Be(PluginCallCodes.PluginFailed);
        unloaded.Should().BeTrue();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => services.AuditSink.WriteAsync("after", "type"));
    }

    [Fact]
    public async Task A_slot_whose_last_call_ends_after_the_dispose_began_is_ending_until_that_call_ends_and_gone_after()
    {
        var context = new PluginLoadContext(PoolFixtureAssemblies.PathOf("PluginForPool"), "pool-slot-test");
        var slot = new PoolInstanceSlot(Guid.NewGuid(), _ => { });
        var instance = new PoolInstance(slot.InstanceId, "stub", new StubFactory(), new StubPlugin(), new AssemblyCode(typeof(StubFactory).Assembly, context), NewServices(slot.InstanceId), slot, new InstanceCapabilities([], new InstanceFacts(null, null, null, null)));
        slot.Publish(instance);
        var running = slot.BeginCall(LifecycleKind.Start);
        var presenceBefore = slot.Presence;

        var ticket = slot.BeginDispose()!;
        var presenceWhileDeferred = slot.Presence;
        await instance.DisposeAsync(slot.ContinueDispose(), new TeardownClock(PoolDeadlines.Teardown, TimeProvider.System), NullLogger.Instance, CancellationToken.None);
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

    [Fact]
    public async Task A_menu_getter_that_hangs_is_entered_once_whoever_asks()
    {
        var context = new PluginLoadContext(PoolFixtureAssemblies.PathOf("PluginForPool"), "pool-menu-test");
        var plugin = new HangingViewsPlugin();
        var slot = new PoolInstanceSlot(Guid.NewGuid(), _ => { });
        var instance = new PoolInstance(slot.InstanceId, "stub", new StubFactory(), plugin, new AssemblyCode(typeof(StubFactory).Assembly, context), NewServices(slot.InstanceId), slot, new InstanceCapabilities([InstanceContracts.Views], new InstanceFacts(null, null, null, null)));
        using var first = new CancellationTokenSource();
        using var second = new CancellationTokenSource();

        var firstRead = instance.MenuAsync(first.Token);
        await plugin.Entered.WaitAsync(HangGuard);
        var secondRead = instance.MenuAsync(second.Token);
        await first.CancelAsync();
        await second.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firstRead).WaitAsync(HangGuard);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => secondRead).WaitAsync(HangGuard);
        var lateRead = instance.MenuAsync(CancellationToken.None);
        plugin.Release();
        var menu = await lateRead.WaitAsync(HangGuard);

        plugin.Entries.Should().Be(1);
        menu.Views.Should().ContainSingle().Which.ViewId.Should().Be("status");
    }

    private static PoolHostServices NewServices(Guid instanceId)
    {
        var request = new CreateInstanceRequest(instanceId, Guid.NewGuid(), new Dictionary<string, string>(), new ScopeGrant("t", "a.dll", "sha", "r", [], true, [], 0, [], null, 10_000, null));
        return TestIdentity.Services(request, new ScriptedPoolCaller(), TimeProvider.System, NullLoggerFactory.Instance);
    }

    private sealed class StubFactory : IPluginFactory
    {
        public string PluginTypeId => "stub";
        public string DisplayName => "stub";
        public string Description => "stub";
        public PluginCategory Category => PluginCategory.Output;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            throw new NotSupportedException();
    }

    private sealed class StubPlugin : IReevePlugin
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class HangingViewsPlugin : IReevePlugin, IPluginViewProvider
    {
        private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int entries;

        public Task Entered => entered.Task;

        public int Entries => Volatile.Read(ref entries);

        public IReadOnlyCollection<PluginViewDescriptor> Views
        {
            get
            {
                Interlocked.Increment(ref entries);
                entered.TrySetResult();
                if (!released.Task.Wait(HangGuard))
                {
                    throw new TimeoutException("The views getter was not released.");
                }

                return [new PluginViewDescriptor("status", "Status")];
            }
        }

        public void Release() => released.TrySetResult();

        public Task<PluginViewContent?> BuildViewAsync(string viewId, CancellationToken ct) => Task.FromResult<PluginViewContent?>(null);

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FailingPlugin : IReevePlugin
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch);

        public ValueTask DisposeAsync() => throw new InvalidOperationException("plugin refused");
    }
}
