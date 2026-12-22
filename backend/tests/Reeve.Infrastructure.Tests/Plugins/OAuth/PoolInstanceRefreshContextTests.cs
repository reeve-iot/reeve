using Reeve.PluginPackaging.Loading;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;
using Reeve.PluginAbstractions;
using NSubstitute;
using Reeve.PluginHost;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Loading;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.OAuth;

public sealed class PoolInstanceRefreshContextTests
{
    private static readonly OAuthRefreshContext Context = new("https://provider.example/token", "client-id", "client-secret");

    [Fact]
    public void A_scope_with_the_backend_registry_writes_it_as_before()
    {
        var instanceId = Guid.NewGuid();

        using (PluginOAuthRefreshContexts.EnterOwnerScope(instanceId))
        {
            OAuthRefreshContextRegistry.Register(instanceId, Context);
        }

        PluginOAuthRefreshContexts.TryGet(instanceId, out var found).Should().BeTrue();
        found.Should().Be(Context);
        using (PluginOAuthRefreshContexts.EnterOwnerScope(instanceId))
        {
            OAuthRefreshContextRegistry.Remove(instanceId);
        }

        PluginOAuthRefreshContexts.TryGet(instanceId, out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_pool_instance_holds_the_context_its_plugin_registers_while_it_runs_and_writes_nothing_to_the_backend_registry()
    {
        var plugin = new RegisteringPlugin(Guid.NewGuid());
        var (instance, slot) = Create(plugin);

        await instance.StartAsync(TimeProvider.System, CancellationToken.None);
        var running = instance.RefreshContext;
        await instance.StopAsync(CancellationToken.None);
        var stopped = instance.RefreshContext;
        await instance.DisposeAsync(slot.ContinueDispose(), new TeardownClock(PoolDeadlines.Teardown, TimeProvider.System), NullLogger.Instance, CancellationToken.None);

        plugin.RegisterFailure.Should().BeNull();
        running.Should().Be(Context);
        stopped.Should().BeNull();
        plugin.WrittenLocallyAfterRegister.Should().BeFalse();
        PluginOAuthRefreshContexts.TryGet(plugin.InstanceId, out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_context_the_plugin_kept_is_not_answered_before_the_instance_runs_nor_once_its_stop_began()
    {
        var plugin = new RegisteringPlugin(Guid.NewGuid()) { KeepsOnStop = true };
        var (instance, slot) = Create(plugin);
        var before = instance.RefreshContext;

        await instance.StartAsync(TimeProvider.System, CancellationToken.None);
        var running = instance.RefreshContext;
        await instance.StopAsync(CancellationToken.None);
        var stopped = instance.RefreshContext;
        await instance.DisposeAsync(slot.ContinueDispose(), new TeardownClock(PoolDeadlines.Teardown, TimeProvider.System), NullLogger.Instance, CancellationToken.None);

        before.Should().BeNull();
        running.Should().Be(Context);
        stopped.Should().BeNull("the plugin still holds the context it did not remove, and the pool answers none for an instance that is stopping");
    }

    [Fact]
    public async Task A_context_the_plugin_removed_is_no_longer_held()
    {
        var plugin = new RegisteringPlugin(Guid.NewGuid()) { RemovesAtStart = true };
        var (instance, slot) = Create(plugin);

        await instance.StartAsync(TimeProvider.System, CancellationToken.None);

        instance.RefreshContext.Should().BeNull();
        await instance.StopAsync(CancellationToken.None);
        await instance.DisposeAsync(slot.ContinueDispose(), new TeardownClock(PoolDeadlines.Teardown, TimeProvider.System), NullLogger.Instance, CancellationToken.None);
    }

    [Fact]
    public async Task A_context_registered_for_another_instance_is_refused_and_nothing_is_held()
    {
        var plugin = new RegisteringPlugin(Guid.NewGuid()) { RegistersFor = Guid.NewGuid() };
        var (instance, slot) = Create(plugin);

        await instance.StartAsync(TimeProvider.System, CancellationToken.None);

        plugin.RegisterFailure.Should().BeOfType<InvalidOperationException>();
        instance.RefreshContext.Should().BeNull();
        await instance.StopAsync(CancellationToken.None);
        await instance.DisposeAsync(slot.ContinueDispose(), new TeardownClock(PoolDeadlines.Teardown, TimeProvider.System), NullLogger.Instance, CancellationToken.None);
    }

    private static (PoolInstance Instance, PoolInstanceSlot Slot) Create(RegisteringPlugin plugin)
    {
        var context = new PluginLoadContext(PoolFixtureAssemblies.PathOf("PluginForPool"), "pool-oauth-scope-test");
        var slot = new PoolInstanceSlot(plugin.InstanceId, _ => { });
        var instance = new PoolInstance(plugin.InstanceId, "stub", new StubFactory(), plugin, context, NewServices(plugin.InstanceId), slot, new InstanceCapabilities([], new InstanceFacts(null, null, null, null, null, null)));
        slot.Publish(instance);
        return (instance, slot);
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

    private static PoolHostServices NewServices(Guid instanceId) =>
        new(
            new HostCallIdentity(instanceId, Guid.NewGuid(), PoolOwners.Instance(instanceId), true),
            new ScopeGrant("stub", "stub.dll", "sha", "replica", [], true, [], 0, [], null, 10_000, null),
            Substitute.For<IPoolCaller>(),
            new HostReplicas(new FixedObservers(null), new BindingHomes(), TimeProvider.System, NullLogger.Instance),
            TimeProvider.System,
            NullLoggerFactory.Instance);

    private sealed class RegisteringPlugin(Guid instanceId) : IReevePlugin
    {
        public Guid InstanceId { get; } = instanceId;

        public Exception? RegisterFailure { get; private set; }

        public bool RemovesAtStart { get; init; }

        public bool KeepsOnStop { get; init; }

        public Guid? RegistersFor { get; init; }

        public bool WrittenLocallyAfterRegister { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            try
            {
                OAuthRefreshContextRegistry.Register(RegistersFor ?? InstanceId, Context);
                WrittenLocallyAfterRegister = PluginOAuthRefreshContexts.TryGet(InstanceId, out _);
                if (RemovesAtStart)
                {
                    OAuthRefreshContextRegistry.Remove(InstanceId);
                }
            }
            catch (Exception exception)
            {
                RegisterFailure = exception;
            }

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            if (!KeepsOnStop)
            {
                Remove();
            }

            return Task.CompletedTask;
        }

        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch);

        public ValueTask DisposeAsync()
        {
            Remove();
            return ValueTask.CompletedTask;
        }

        private void Remove()
        {
            OAuthRefreshContextRegistry.Remove(InstanceId);
        }
    }
}
