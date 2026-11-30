using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Lifecycle;

public sealed class GenerationRefusedStartTests : PluginInstanceManagerExitTestBase
{
    private readonly string _database = "refused_start_" + Guid.NewGuid().ToString("N");
    private readonly ScriptedRowStore _rows = new();
    private readonly RefusingGuard _guard = new();
    private readonly List<CountingPlugin> _built = [];

    protected override IPluginInstanceRowStore CreateInstanceRowStore(IServiceScopeFactory scopeFactory) => _rows;

    protected override IPluginGenerationGuard CreateGenerationGuard() => _guard;

    protected override IServiceScopeFactory ScopeFactory(IServiceCollection services)
    {
        services.AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(_database));
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddScoped(provider => IntegrationSettingsStoreTestFactory.Create(
            provider.GetRequiredService<ReeveDbContext>(), new EphemeralDataProtectionProvider(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance));
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    [Fact]
    public async Task A_start_refused_at_publish_does_not_register_and_the_plugin_it_built_is_disposed()
    {
        _guard.Refusals = 1;
        var manager = NewManager(new BuildingFactory(_built));
        _rows.Cooperative = false;
        var id = Guid.NewGuid();
        var start = manager.StartInstanceWithResultAsync(id, default);
        (await _rows.NextReadAsync()).Release(new PluginInstanceRow(TypeId, true, 1));

        var result = await start.WaitAsync(ScriptedRowStore.Guard);
        await manager.SettledAsync(id).WaitAsync(ScriptedRowStore.Guard);

        result.Should().BeOfType<CallResult.Cancelled>("a refused start is superseded; the newer generation starts the instance");
        manager.IsInstanceRunning(id).Should().BeFalse();
        ((IRunningPluginInstances)manager).RunningRevisions().Should().BeEmpty();
        _built.Should().ContainSingle().Which.Disposes.Should().BeGreaterThan(0, "the copy the refused start built is not left behind");
    }

    [Fact]
    public async Task A_start_after_a_refused_one_registers_only_its_own_copy()
    {
        _guard.Refusals = 1;
        var manager = NewManager(new BuildingFactory(_built));
        _rows.Cooperative = false;
        var id = Guid.NewGuid();
        var refused = manager.StartInstanceWithResultAsync(id, default);
        (await _rows.NextReadAsync()).Release(new PluginInstanceRow(TypeId, true, 1));
        await refused.WaitAsync(ScriptedRowStore.Guard);

        var next = manager.StartInstanceWithResultAsync(id, default);
        (await _rows.NextReadAsync()).Release(new PluginInstanceRow(TypeId, true, 1));
        var result = await next.WaitAsync(ScriptedRowStore.Guard);

        result.Should().BeOfType<CallResult.Ok>(result.ToString());
        _built.Should().HaveCount(2);
        _built[1].Disposes.Should().Be(0);
        manager.GetLoadedPlugin(id).Should().BeSameAs(_built[1], "only the copy the generation admitted is registered");
    }

    [Fact]
    public async Task A_start_the_generation_admits_enters_the_running_map()
    {
        var manager = NewManager(new BuildingFactory(_built));
        _rows.Cooperative = false;
        var id = Guid.NewGuid();
        var start = manager.StartInstanceWithResultAsync(id, default);
        (await _rows.NextReadAsync()).Release(new PluginInstanceRow(TypeId, true, 1));

        var result = await start.WaitAsync(ScriptedRowStore.Guard);

        result.Should().BeOfType<CallResult.Ok>(result.ToString());
        manager.IsInstanceRunning(id).Should().BeTrue();
        _built.Should().ContainSingle().Which.Disposes.Should().Be(0);
    }

    private sealed class CountingPlugin : IReevePlugin
    {
        private int _disposes;

        public int Disposes => Volatile.Read(ref _disposes);

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposes);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RefusingGuard : IPluginGenerationGuard
    {
        public int Refusals { get; set; }

        public Reeve.Cluster.IGeneration? BeginBuild() => null;

        public bool TryArm(string pluginTypeId, Reeve.Cluster.IGeneration? builtOn, Func<bool> publish) => publish();

        public bool TryRegister(Guid instanceId, Reeve.Cluster.IGeneration? builtOn, Func<bool> publish)
        {
            if (Refusals > 0)
            {
                Refusals--;
                return false;
            }

            return publish();
        }

        public IPluginDispatchView OpenDispatch() => PermissivePluginGenerationGuard.Instance.OpenDispatch();
    }

    private sealed class BuildingFactory(List<CountingPlugin> built) : IPluginFactory
    {
        public string PluginTypeId => TypeId;
        public string DisplayName => "Building";
        public string Description => "Builds one plugin per start so a refused copy can be told from the one that registers.";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
        {
            var plugin = new CountingPlugin();
            built.Add(plugin);
            return plugin;
        }
    }
}
