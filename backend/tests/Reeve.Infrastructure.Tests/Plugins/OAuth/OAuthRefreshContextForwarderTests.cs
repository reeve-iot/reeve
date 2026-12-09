using Reeve.PluginPackaging.Loading;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.PluginAbstractions;
using NSubstitute;
using Reeve.PluginHost;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Loading;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.OAuth;

public sealed class OAuthRefreshContextForwarderTests
{
    private static readonly OAuthRefreshContext Context = new("https://provider.example/token", "client-id", "client-secret");

    [Fact]
    public void A_scope_without_a_forwarder_writes_the_registry_as_before()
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
    public async Task A_scope_with_a_forwarder_forwards_and_writes_nothing_locally()
    {
        var plugin = new RegisteringPlugin(Guid.NewGuid());
        var forwarded = new List<OAuthRefreshContext?>();

        await RunAsync(plugin, context =>
        {
            lock (forwarded)
            {
                forwarded.Add(context);
            }
        });

        plugin.RegisterFailure.Should().BeNull();
        forwarded.Should().Equal(Context, null, null);
        plugin.WrittenLocallyAfterRegister.Should().BeFalse();
        PluginOAuthRefreshContexts.TryGet(plugin.InstanceId, out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_forwarder_that_throws_fails_register_and_not_remove()
    {
        var plugin = new RegisteringPlugin(Guid.NewGuid());

        await RunAsync(plugin, _ => throw new InvalidOperationException("forwarder refused"));

        plugin.RegisterFailure.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Be("forwarder refused");
        plugin.RemovesReturned.Should().Be(2);
        PluginOAuthRefreshContexts.TryGet(plugin.InstanceId, out _).Should().BeFalse();
    }

    private static async Task RunAsync(RegisteringPlugin plugin, Action<OAuthRefreshContext?> forward)
    {
        var context = new PluginLoadContext(PoolFixtureAssemblies.PathOf("PluginForPool"), "pool-oauth-scope-test");
        var slot = new PoolInstanceSlot(plugin.InstanceId, _ => { });
        var instance = new PoolInstance(plugin.InstanceId, "stub", new StubFactory(), plugin, context, NewServices(plugin.InstanceId), slot, forward, new InstanceCapabilities([], new InstanceFacts(null, null, null, null, null, null)));
        slot.Publish(instance);
        await instance.StartAsync(TimeProvider.System, CancellationToken.None);
        await instance.StopAsync(CancellationToken.None);
        await instance.DisposeAsync(slot.ContinueDispose(), new TeardownClock(PoolDeadlines.Teardown, TimeProvider.System), NullLogger.Instance, CancellationToken.None);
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
            TimeProvider.System,
            NullLoggerFactory.Instance,
            connectsFromOutside: false);

    private sealed class RegisteringPlugin(Guid instanceId) : IReevePlugin
    {
        private int removesReturned;

        public Guid InstanceId { get; } = instanceId;

        public Exception? RegisterFailure { get; private set; }

        public bool WrittenLocallyAfterRegister { get; private set; }

        public int RemovesReturned => Volatile.Read(ref removesReturned);

        public Task StartAsync(CancellationToken cancellationToken)
        {
            try
            {
                OAuthRefreshContextRegistry.Register(InstanceId, Context);
                WrittenLocallyAfterRegister = PluginOAuthRefreshContexts.TryGet(InstanceId, out _);
            }
            catch (Exception exception)
            {
                RegisterFailure = exception;
            }

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            Remove();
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
            Interlocked.Increment(ref removesReturned);
        }
    }
}
