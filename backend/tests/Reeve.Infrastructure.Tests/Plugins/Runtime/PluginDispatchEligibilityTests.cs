using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Automations;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class PluginDispatchEligibilityTests : PluginInstanceManagerExitTestCore
{
    private readonly string databaseName = "pim_dispatch_" + Guid.NewGuid().ToString("N");

    protected override IServiceScopeFactory ScopeFactory(IServiceCollection services)
    {
        services.AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(databaseName));
        services.AddScoped(_ => _audit);
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddScoped<PluginSensitiveConfigMigrator, Reeve.Infrastructure.Tests.Plugins.ConfigMigratorWithoutDatabaseLocks>();
        services.AddScoped(provider => IntegrationSettingsStoreTestFactory.Create(
            provider.GetRequiredService<ReeveDbContext>(), new EphemeralDataProtectionProvider(),
            NullLogger<IntegrationSettingsStore>.Instance));
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    protected override DomainMetrics CreateMetrics() => TestDomainMetrics.Create();

    [Fact]
    public async Task A_running_instance_is_not_dispatched_to_while_the_replica_is_ineligible()
    {
        var manager = NewManager(new DispatchablePluginFactory());
        AddInstanceRow();
        await manager.StartInstanceAsync(_instanceId, default);
        manager.GetInputPlugin(_instanceId).Should().NotBeNull();

        _eligibility.Fence();

        manager.GetInputPlugin(_instanceId).Should().BeNull();
        manager.GetOutputPlugin(_instanceId).Should().BeNull();
        manager.GetOutputPlugins().Should().BeEmpty();
        manager.IsInstanceRunning(_instanceId).Should().BeTrue("the instance itself keeps running; only dispatch to it stops");

        _eligibility.TryReadmit(_eligibility.Fences).Should().BeTrue();

        manager.GetInputPlugin(_instanceId).Should().NotBeNull();
        manager.GetOutputPlugins().Should().ContainSingle();
        await manager.StopInstanceAsync(_instanceId, default);
    }

    [Fact]
    public async Task A_fenced_replica_hands_out_no_peer_callable_instance_and_a_serving_one_does()
    {
        var manager = NewManager(new DispatchablePluginFactory());
        AddInstanceRow();
        await manager.StartInstanceAsync(_instanceId, default);
        var caller = new PluginPeerInvokeAccess(Guid.NewGuid(), "caller-type", manager, NSubstitute.Substitute.For<IPluginAuditSink>());
        manager.GetPeerCallableInstances().Should().ContainSingle(p => p.InstanceId == _instanceId);
        caller.GetPeers().Should().ContainSingle(p => p.InstanceId == _instanceId);

        _eligibility.Fence();

        manager.GetPeerCallableInstances().Should().BeEmpty();
        caller.GetPeers().Should().BeEmpty();
        await caller.Invoking(c => c.InvokeAsync(TypeId, "{}")).Should().ThrowAsync<PeerPluginNotAvailableException>();
        manager.IsInstanceRunning(_instanceId).Should().BeTrue("the instance itself keeps running; only dispatch to it stops");

        _eligibility.TryReadmit(_eligibility.Fences).Should().BeTrue();

        manager.GetPeerCallableInstances().Should().ContainSingle(p => p.InstanceId == _instanceId);
        (await caller.InvokeAsync(TypeId, "{}")).Should().Be("pong");
        await manager.StopInstanceAsync(_instanceId, default);
    }

    [Fact]
    public async Task A_fenced_replica_hands_out_no_discovery_provider_and_a_serving_one_does()
    {
        var manager = NewManager(new DispatchablePluginFactory());
        AddInstanceRow();
        await manager.StartInstanceAsync(_instanceId, default);
        manager.GetDiscoveryProviders().Should().ContainSingle();

        _eligibility.Fence();

        manager.GetDiscoveryProviders().Should().BeEmpty();

        _eligibility.TryReadmit(_eligibility.Fences).Should().BeTrue();

        manager.GetDiscoveryProviders().Should().ContainSingle();
        await manager.StopInstanceAsync(_instanceId, default);
    }

    [Fact]
    public async Task A_plugin_types_output_locator_returns_only_its_own_types_running_instances()
    {
        const string otherTypeId = "another-package";
        var other = Guid.NewGuid();
        var manager = NewManager(new DispatchablePluginFactory());
        Registry.TryRegister(new DispatchablePluginFactory(otherTypeId), PluginFactoryOrigin.HotNativeInstall, Registered)
            .Should().BeTrue();
        AddInstanceRow();
        AddInstanceRow(other, otherTypeId);
        await manager.StartInstanceAsync(_instanceId, default);
        await manager.StartInstanceAsync(other, default);
        manager.GetOutputPlugins().Select(p => p.InstanceId).Should().BeEquivalentTo([_instanceId, other]);

        new OwnTypeOutputPluginLocator(manager, TypeId).GetOutputPlugins().Select(p => p.InstanceId)
            .Should().Equal(_instanceId);
        new OwnTypeOutputPluginLocator(manager, otherTypeId.ToUpperInvariant()).GetOutputPlugins().Select(p => p.InstanceId)
            .Should().Equal(other);

        _eligibility.Fence();
        new OwnTypeOutputPluginLocator(manager, TypeId).GetOutputPlugins().Should().BeEmpty();
        _eligibility.TryReadmit(_eligibility.Fences).Should().BeTrue();
        await manager.StopInstanceAsync(other, default);
        await manager.StopInstanceAsync(_instanceId, default);
    }

    private void AddInstanceRow() => AddInstanceRow(_instanceId, TypeId);

    private void AddInstanceRow(Guid instanceId, string typeId)
    {
        using var db = new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(databaseName).Options);
        db.PluginInstances.Add(new Reeve.Domain.Entities.PluginInstance(instanceId, typeId, "Instance", true, DateTimeOffset.UtcNow));
        db.SaveChanges();
    }

    private sealed class DispatchablePluginFactory(string typeId = TypeId) : IPluginFactory
    {
        public string PluginTypeId => typeId;
        public string DisplayName => "Dispatch test";
        public string Description => "An input and output plugin that accepts everything.";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];
        public IReadOnlyList<string> RequestedPermissions => [];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            new DispatchablePlugin();
    }

    private sealed class DispatchablePlugin : IInputPlugin, IOutputPlugin, IPeerCallHandler, IDiscoveryProvider
    {
        public string ProviderType => "dispatch-test";
        public Task<IReadOnlyList<DiscoveredCandidate>> DiscoverAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DiscoveredCandidate>>([]);
        public Task<string> HandlePeerCallAsync(PeerCallContext caller, string payload, CancellationToken ct) => Task.FromResult("pong");
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task TriggerResyncAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
}
