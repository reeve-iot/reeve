using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Navigation;
using Reeve.PluginAbstractions.Views;
using Reeve.Workloads.EntityFrameworkCore.Persistence;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginManagementServiceReloadNotRunningTests : IDisposable
{
    private const string ModelOnly = "Host=model-only;Database=model-only";

    private readonly Guid _instanceId = Guid.NewGuid();
    private readonly IPluginInstanceManager _instances = Substitute.For<IPluginInstanceManager>();
    private readonly FixedPoolHostRefusals _refusals = FixedPoolHostRefusals.Never();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();
    private readonly ReeveDbContext _db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .Options);

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task An_enabled_instance_that_is_not_running_is_not_told_to_enable_it_and_is_pointed_at_its_health()
    {
        var message = await RefusalOfAsync(isEnabled: true);

        message.Should().Contain($"'{_instanceId}' is not running on this replica");
        message.Should().NotContainEquivalentOf("enable it");
        message.Should().Contain("health");
    }

    [Fact]
    public async Task A_disabled_instance_that_is_not_running_is_told_to_enable_it()
    {
        var message = await RefusalOfAsync(isEnabled: false);

        message.Should().Contain($"'{_instanceId}' is not running").And.Contain("Enable it");
    }

    [Fact]
    public async Task A_navigation_entry_targeting_an_undeclared_view_is_dropped_without_dropping_the_valid_entries_after_it()
    {
        _db.PluginInstances.Add(new PluginInstance(_instanceId, "plugin.test", "Nav Test", true, DateTimeOffset.UnixEpoch));
        await _db.SaveChangesAsync();
        _instances.GetLoadedOrRemotePlugin(_instanceId).Returns(new NavigationPlugin());

        var entries = await CreateService().GetNavigationEntriesAsync(Guid.NewGuid(), CancellationToken.None);

        entries.Should().ContainSingle().Which.ViewId.Should().Be("declared");
    }

    [Fact]
    public async Task A_plugin_without_navigation_contributes_no_entries()
    {
        _db.PluginInstances.Add(new PluginInstance(_instanceId, "plugin.test", "Nav Test", true, DateTimeOffset.UnixEpoch));
        await _db.SaveChangesAsync();
        _instances.GetLoadedOrRemotePlugin(_instanceId).Returns(new BarePlugin());

        var entries = await CreateService().GetNavigationEntriesAsync(Guid.NewGuid(), CancellationToken.None);

        entries.Should().BeEmpty();
    }

    [Theory]
    [InlineData(NavigationFault.EntriesGetterThrows)]
    [InlineData(NavigationFault.ViewsGetterThrows)]
    public async Task A_plugin_whose_navigation_getter_throws_is_skipped_while_other_plugins_keep_their_entries(NavigationFault fault)
    {
        var healthyId = Guid.NewGuid();
        _db.PluginInstances.Add(new PluginInstance(_instanceId, "plugin.faulty", "A Faulty", true, DateTimeOffset.UnixEpoch));
        _db.PluginInstances.Add(new PluginInstance(healthyId, "plugin.healthy", "B Healthy", true, DateTimeOffset.UnixEpoch));
        await _db.SaveChangesAsync();
        _instances.GetLoadedOrRemotePlugin(_instanceId).Returns(new FaultyNavigationPlugin(fault));
        _instances.GetLoadedOrRemotePlugin(healthyId).Returns(new NavigationPlugin());

        var entries = await CreateService().GetNavigationEntriesAsync(Guid.NewGuid(), CancellationToken.None);

        entries.Should().ContainSingle().Which.InstanceId.Should().Be(healthyId);
    }

    [Fact]
    public async Task A_navigation_entry_is_dropped_when_the_plugin_exposes_no_views()
    {
        _db.PluginInstances.Add(new PluginInstance(_instanceId, "plugin.test", "Nav Test", true, DateTimeOffset.UnixEpoch));
        await _db.SaveChangesAsync();
        _instances.GetLoadedOrRemotePlugin(_instanceId).Returns(new NavigationOnlyPlugin());

        var entries = await CreateService().GetNavigationEntriesAsync(Guid.NewGuid(), CancellationToken.None);

        entries.Should().BeEmpty();
    }

    public enum NavigationFault { EntriesGetterThrows, ViewsGetterThrows }

    private class BarePlugin : IReevePlugin
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class NavigationOnlyPlugin : BarePlugin, IPluginNavigationProvider
    {
        public IReadOnlyCollection<PluginNavEntryDescriptor> NavigationEntries => [new PluginNavEntryDescriptor("Entry", "view")];
    }

    private sealed class FaultyNavigationPlugin(NavigationFault fault) : BarePlugin, IPluginNavigationProvider, IPluginViewProvider
    {
        public IReadOnlyCollection<PluginNavEntryDescriptor> NavigationEntries =>
            fault == NavigationFault.EntriesGetterThrows
                ? throw new InvalidOperationException("entries")
                : [new PluginNavEntryDescriptor("Entry", "view")];

        public IReadOnlyCollection<PluginViewDescriptor> Views =>
            fault == NavigationFault.ViewsGetterThrows
                ? throw new InvalidOperationException("views")
                : [new PluginViewDescriptor("view", "View")];

        public Task<PluginViewContent?> BuildViewAsync(string viewId, CancellationToken ct) =>
            Task.FromResult<PluginViewContent?>(null);
    }

    private sealed class NavigationPlugin : IReevePlugin, IPluginNavigationProvider, IPluginViewProvider
    {
        public IReadOnlyCollection<PluginNavEntryDescriptor> NavigationEntries =>
        [
            new PluginNavEntryDescriptor("Undeclared", "undeclared"),
            new PluginNavEntryDescriptor("Declared", "declared"),
        ];
        public IReadOnlyCollection<PluginViewDescriptor> Views => [new PluginViewDescriptor("declared", "Declared")];
        public Task<PluginViewContent?> BuildViewAsync(string viewId, CancellationToken ct)
            => Task.FromResult<PluginViewContent?>(null);
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task A_reload_on_a_replica_that_does_not_host_the_pool_of_the_instance_is_refused_with_the_name_of_the_host()
    {
        _refusals.RefusingEveryInstance("The plugin instance runs in the pool 'garage', hosted by replica 'reeve-1'. This replica cannot reach it (not_pool_host).");

        var thrown = await FluentActions
            .Awaiting(() => ReloadNotRunningAsync())
            .Should().ThrowAsync<PluginInstanceNotPoolHostException>();

        thrown.Which.Message.Should().Contain("hosted by replica 'reeve-1'");
    }

    [Fact]
    public async Task A_resync_on_a_replica_that_does_not_host_the_pool_of_the_instance_is_refused_with_the_name_of_the_host_and_not_as_not_an_input_plugin()
    {
        _db.PluginInstances.Add(new PluginInstance(_instanceId, "plugin.test", "Resync Test", true, DateTimeOffset.UnixEpoch));
        await _db.SaveChangesAsync();
        _instances.GetInputPlugin(_instanceId).Returns((IInputPlugin?)null);
        _refusals.RefusingEveryInstance("The plugin instance runs in the pool 'garage', hosted by replica 'reeve-1'. This replica cannot reach it (not_pool_host).");

        var thrown = await FluentActions
            .Awaiting(() => CreateService().TriggerResyncAsync(Guid.NewGuid(), _instanceId, CancellationToken.None))
            .Should().ThrowAsync<PluginInstanceNotPoolHostException>();

        thrown.Which.Message.Should().Contain("hosted by replica 'reeve-1'");
    }

    [Fact]
    public async Task A_resync_of_an_instance_that_is_not_running_here_and_runs_in_no_foreign_pool_keeps_its_not_an_input_plugin_refusal()
    {
        _db.PluginInstances.Add(new PluginInstance(_instanceId, "plugin.test", "Resync Test", true, DateTimeOffset.UnixEpoch));
        await _db.SaveChangesAsync();
        _instances.GetInputPlugin(_instanceId).Returns((IInputPlugin?)null);

        await FluentActions
            .Awaiting(() => CreateService().TriggerResyncAsync(Guid.NewGuid(), _instanceId, CancellationToken.None))
            .Should().ThrowAsync<PluginNotInputException>();
    }

    [Fact]
    public async Task An_accepted_reload_of_a_supervised_instance_answers_success_while_this_replica_still_reads_it_starting()
    {
        _db.PluginInstances.Add(new PluginInstance(_instanceId, "plugin.test", "Reload Test", true, DateTimeOffset.UnixEpoch));
        await _db.SaveChangesAsync();
        _instances.GetHealthSnapshot(_instanceId).Returns(
            new PluginRuntimeHealthSnapshot(PluginHealthStatus.Healthy, null, null, 0, null, null, "plugin.test"));
        _instances.IsSupervised(_instanceId).Returns(true);
        _instances.IsInstanceRunning(_instanceId).Returns(false);
        _instances.ReloadPluginInstanceAsync(_instanceId, Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        var answer = await CreateService().ReloadInstanceAsync(Guid.NewGuid(), _instanceId, CancellationToken.None);

        answer.InstanceId.Should().Be(_instanceId);
        await _audit.Received(1).WriteAsync(Arg.Is<Reeve.Application.Auditing.AuditEntry>(entry => entry.Action == "plugin.reload.completed"), Arg.Any<CancellationToken>());
        await _audit.DidNotReceive().WriteAsync(Arg.Is<Reeve.Application.Auditing.AuditEntry>(entry => entry.Action == "plugin.reload.failed"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_response_of_a_supervised_instance_lists_its_action_flows_as_any_other_does()
    {
        _db.PluginInstances.Add(new PluginInstance(_instanceId, "plugin.test", "Actions Test", true, DateTimeOffset.UnixEpoch));
        await _db.SaveChangesAsync();
        _instances.GetHealthSnapshot(_instanceId).Returns(
            new PluginRuntimeHealthSnapshot(PluginHealthStatus.Healthy, null, null, 0, null, null, "plugin.test"));
        _instances.GetLoadedOrRemotePlugin(_instanceId).Returns(new ActionPlugin());
        var registry = new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]));
        var flows = new Reeve.Infrastructure.Plugins.Flows.PluginFlows(
            new Reeve.Infrastructure.Plugins.Flows.InProcessPluginFlows(registry, _instances), null!, registry, _instances);
        var service = CreateService(flows);

        var offered = await service.GetInstanceAsync(Guid.NewGuid(), _instanceId, CancellationToken.None);
        _instances.IsSupervised(_instanceId).Returns(true);
        var supervised = await service.GetInstanceAsync(Guid.NewGuid(), _instanceId, CancellationToken.None);

        offered.InstanceActions.Should().Contain(action => action.Kind == Reeve.Contracts.PluginInstanceActionKind.Flow);
        supervised.InstanceActions.Should().Contain(action => action.Kind == Reeve.Contracts.PluginInstanceActionKind.Flow);
    }

    private sealed class ActionPlugin : BarePlugin, Reeve.PluginAbstractions.Actions.IInstanceActionFlowProvider
    {
        public IReadOnlyCollection<Reeve.PluginAbstractions.Actions.IInstanceActionFlow> InstanceActionFlows => [new Flow()];

        private sealed class Flow : Reeve.PluginAbstractions.Actions.IInstanceActionFlow
        {
            public string ActionId => "commission";
            public string Label => "Commission a device";
            public Reeve.PluginAbstractions.Configuration.ConfigFlowStep StartStep => Reeve.PluginAbstractions.Configuration.ConfigFlowStep.Form("s1", "Enter code", []);
            public Task<Reeve.PluginAbstractions.Configuration.ConfigFlowResult> SubmitAsync(
                string stepId, IReadOnlyDictionary<string, object?> answers, Reeve.PluginAbstractions.Actions.InstanceActionContext context, CancellationToken cancellationToken)
                => Task.FromResult<Reeve.PluginAbstractions.Configuration.ConfigFlowResult>(new Reeve.PluginAbstractions.Configuration.ConfigFlowResult.Finish(new()));
        }
    }

    private async Task ReloadNotRunningAsync()
    {
        _db.PluginInstances.Add(new PluginInstance(_instanceId, "plugin.test", "Reload Test", true, DateTimeOffset.UnixEpoch));
        await _db.SaveChangesAsync();
        _instances.GetHealthSnapshot(_instanceId).Returns(
            new PluginRuntimeHealthSnapshot(PluginHealthStatus.Faulted, "refused", null, 0, "refused", null, "plugin.test"));
        _instances.ReloadPluginInstanceAsync(_instanceId, Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new PluginInstanceNotRunningException(_instanceId)));
        await CreateService().ReloadInstanceAsync(Guid.NewGuid(), _instanceId, CancellationToken.None);
    }

    private async Task<string> RefusalOfAsync(bool isEnabled)
    {
        _db.PluginInstances.Add(new PluginInstance(_instanceId, "plugin.test", "Reload Test", isEnabled, DateTimeOffset.UnixEpoch));
        await _db.SaveChangesAsync();
        _instances.GetHealthSnapshot(_instanceId).Returns(
            new PluginRuntimeHealthSnapshot(PluginHealthStatus.Faulted, "refused", null, 0, "refused", null, "plugin.test"));
        _instances.ReloadPluginInstanceAsync(_instanceId, Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new PluginInstanceNotRunningException(_instanceId)));

        var thrown = await FluentActions
            .Awaiting(() => CreateService().ReloadInstanceAsync(Guid.NewGuid(), _instanceId, CancellationToken.None))
            .Should().ThrowAsync<InvalidOperationException>();
        return thrown.Which.Message;
    }

    private PluginManagementService CreateService(Reeve.Infrastructure.Plugins.Flows.IPluginFlows? flows = null)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(DateTimeOffset.UnixEpoch);

        return new PluginManagementService(
            _db,
            Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>(),
            Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelJobSignal>(),
            new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([])),
            new Reeve.Infrastructure.Secrets.SecretProviderRegistry([]),
            _instances,
            Substitute.For<IPluginAssemblyChangeStore>(),
            _audit,
            Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(
                _db,
                DataProtectionProvider.Create(nameof(PluginManagementServiceReloadNotRunningTests)),
                NullLogger<IntegrationSettingsStore>.Instance),
            Substitute.For<IAuthorizationService>(),
            clock,
            new StaticOptionsMonitor<PluginsOptions>(new PluginsOptions()),
            Substitute.For<Reeve.Infrastructure.Workloads.Consent.IDeploymentConsentStore>(),
            Substitute.For<Reeve.Workloads.Abstractions.IWorkloadInstanceRepository>(),
            new WorkloadsDbContext(
                new DbContextOptionsBuilder<WorkloadsDbContext>().UseNpgsql(ModelOnly).Options, new WorkloadsStoreOptions()),
            replicaIdentity: Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>(),
            activeUpdates: Substitute.For<IActivePluginUpdates>(),
            consentEnforcer: null,
            historySweep: new Reeve.Infrastructure.Devices.DeviceHistorySweepSignal(TimeProvider.System, new Reeve.Infrastructure.Tests.Cluster.FakeClusterBus()), workloadParameterSecretCodec: new Reeve.Workloads.Core.WorkloadParameterSecretCodec(DataProtectionProvider.Create("plugin-management-tests")), deviceAlerts: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), changeLog: Substitute.For<Reeve.Cluster.IChangeLog>(),
            activationGate: new PluginTypeActivationGate(),
            artifactStore: Substitute.For<IPluginArtifactStore>(),
            distributedLockProvider: Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>(),
            pluginHealthView: TestPluginHealth.Local(_instances),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>(), runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            flows: flows ?? Substitute.For<Reeve.Infrastructure.Plugins.Flows.IPluginFlows>(),
            poolHostRefusals: _refusals);
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
        where T : class
    {
        public T CurrentValue { get; } = value;
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
