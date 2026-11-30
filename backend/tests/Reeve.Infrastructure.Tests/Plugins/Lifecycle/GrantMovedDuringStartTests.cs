using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Cluster;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Cluster.Generations;
using Reeve.Infrastructure.Tests.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Lifecycle;

public sealed class GrantMovedDuringStartTests : PluginInstanceManagerExitTestBase
{
    private const string OtherType = "acme-other-type";
    private static readonly Guid Repository = Guid.NewGuid();

    private readonly string _database = "grant_moved_" + Guid.NewGuid().ToString("N");
    private readonly ScriptedRowStore _rows = new();
    private readonly FakeGenerationStore _generations = new();
    private readonly List<BuiltPlugin> _built = [];

    protected override IPluginInstanceRowStore CreateInstanceRowStore(IServiceScopeFactory scopeFactory) => _rows;

    protected override IPluginGenerationGuard CreateGenerationGuard()
    {
        var scopes = Substitute.For<IClusterScopeAccessor>();
        scopes.Current.Returns((IClusterScope?)null);
        return new PluginGenerationGuard(_generations, scopes);
    }

    protected override IServiceScopeFactory ScopeFactory(IServiceCollection services)
    {
        services.AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(_database));
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddScoped(provider => IntegrationSettingsStoreTestFactory.Create(
            provider.GetRequiredService<ReeveDbContext>(), new EphemeralDataProtectionProvider(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance));
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private static PluginGrant Grant(string type, params string[] codes) => new(Repository, type, codes, [], [], DateTimeOffset.UtcNow);

    private PluginGrantState PublishGrants(PluginGrantState? previous, params PluginGrant[] grants)
    {
        var state = PluginGrantState.Build(grants, previous);
        _generations.Publish(("plugin_grant", state));
        return state;
    }

    private void PublishRow(Guid id) =>
        _generations.Publish(
            ("plugin_instance", PluginInstanceState.Build([(id, TypeId, true, 1L)], null)),
            ("plugin_grant", PluginGrantState.Build([], null)));

    private async Task<(PluginInstanceManager Manager, Guid Id, TaskCompletionSource Release, Task<CallResult> Start)> StartHeldAsync()
    {
        _rows.Cooperative = false;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = NewManager(new HoldingFactory(_built, entered, release.Task));
        var id = Guid.NewGuid();
        PublishRow(id);
        PublishGrants(null, Grant(TypeId, PluginPermissions.DevicesRead));
        var start = manager.StartInstanceWithResultAsync(id, default);
        (await _rows.NextReadAsync()).Release(new PluginInstanceRow(TypeId, true, 1));
        await entered.Task.WaitAsync(ScriptedRowStore.Guard);
        return (manager, id, release, start);
    }

    [Fact]
    public async Task A_start_in_flight_while_its_types_grant_is_revoked_does_not_publish_on_the_old_grant()
    {
        var (manager, id, release, start) = await StartHeldAsync();
        PublishGrants(_generations.Current!.Get<PluginGrantState>("plugin_grant"), Grant(TypeId));

        release.SetResult();
        var result = await start.WaitAsync(ScriptedRowStore.Guard);
        await manager.SettledAsync(id).WaitAsync(ScriptedRowStore.Guard);

        result.Should().BeOfType<CallResult.Cancelled>("the facade was built before the revocation, so it must not become reachable");
        manager.IsInstanceRunning(id).Should().BeFalse();
        ((IRunningPluginGrants)manager).RunningGrants().Should().BeEmpty();
        _built.Should().ContainSingle().Which.Disposes.Should().BeGreaterThan(0, "the copy built on the old grant is not left behind");
    }

    [Fact]
    public async Task A_start_in_flight_while_another_types_grant_changes_still_publishes()
    {
        var (manager, id, release, start) = await StartHeldAsync();
        PublishGrants(_generations.Current!.Get<PluginGrantState>("plugin_grant"),
            Grant(TypeId, PluginPermissions.DevicesRead), Grant(OtherType, PluginPermissions.HttpOutbound));

        release.SetResult();
        var result = await start.WaitAsync(ScriptedRowStore.Guard);

        result.Should().BeOfType<CallResult.Ok>(result.ToString(), "the state of this start's own type is the object it was built from");
        manager.IsInstanceRunning(id).Should().BeTrue();
    }

    [Fact]
    public async Task A_start_that_began_after_the_revocation_publishes()
    {
        _rows.Cooperative = false;
        var manager = NewManager(new HoldingFactory(_built, new TaskCompletionSource(), Task.CompletedTask));
        var id = Guid.NewGuid();
        PublishRow(id);
        PublishGrants(null, Grant(TypeId));

        var start = manager.StartInstanceWithResultAsync(id, default);
        (await _rows.NextReadAsync()).Release(new PluginInstanceRow(TypeId, true, 1));
        var result = await start.WaitAsync(ScriptedRowStore.Guard);

        result.Should().BeOfType<CallResult.Ok>(result.ToString());
    }

    private sealed class BuiltPlugin(TaskCompletionSource entered, Task release) : IReevePlugin
    {
        private int _disposes;

        public int Disposes => Volatile.Read(ref _disposes);

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            entered.TrySetResult();
            await release.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposes);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class HoldingFactory(List<BuiltPlugin> built, TaskCompletionSource entered, Task release) : IPluginFactory
    {
        public string PluginTypeId => TypeId;
        public string DisplayName => "Holding";
        public string Description => "Builds a plugin whose start waits for the test.";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
        {
            var plugin = new BuiltPlugin(entered, release);
            built.Add(plugin);
            return plugin;
        }
    }
}
