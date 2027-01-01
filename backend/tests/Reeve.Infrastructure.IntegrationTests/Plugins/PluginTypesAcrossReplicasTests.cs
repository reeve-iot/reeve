using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Generations;
using Reeve.Application.Versioning;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Builds;
using Reeve.Infrastructure.Plugins.Catalogue;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Tests.Shared;
using Reeve.Tests.Shared.Fakes;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginTypesAcrossReplicasTests : IAsyncLifetime
{
    private const string TypeId = "acme.driver";
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);

    private readonly string database = Guid.NewGuid().ToString("n");
    private readonly FakeTimeProvider clock = new(DateTimeOffset.UtcNow);
    private BackendTestCluster cluster = null!;

    private IServiceProvider Installing => cluster.Silos[0].Main;

    private IServiceProvider Peer => cluster.Silos[1].Main;

    public async ValueTask InitializeAsync()
    {
        await (await TestDbContextFactory.CreateAsync(database)).DisposeAsync();
        cluster = await BackendTestCluster.StartAsync(2, new SiloSetup { Services = AddPluginTypes, Clock = clock });
    }

    public ValueTask DisposeAsync() => cluster.DisposeAsync();

    [Fact]
    public async Task An_installation_written_on_one_replica_is_offered_on_the_other_when_the_change_arrives()
    {
        await Peer.GetRequiredService<SignalledInstallationRecords>().FirstRead.WaitAsync(HangGuard, TestContext.Current.CancellationToken);

        await InstallAsync();
        Registry(Installing).IsLoaded(TypeId).Should().BeTrue();
        Registry(Peer).IsLoaded(TypeId).Should().BeFalse();

        Peer.GetRequiredService<FakePluginConfigView>().Publish();

        await Spin.UntilAsync(() => Registry(Peer).IsLoaded(TypeId), because: "the change did not reach the registry of the other replica");
    }

    private async Task InstallAsync()
    {
        var installation = new PluginInstallation(Guid.NewGuid(), TypeId, "1.0.0", Guid.NewGuid(), DateTimeOffset.UtcNow);
        installation.SetArtifactSnapshot(StoredPlugins.Digest, StoredPlugins.Manifest(TypeId).ToJsonString());
        await using (var scope = Installing.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.PluginInstallations.Add(installation);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await Installing.GetRequiredService<IPluginTypeView>().RefreshAsync(TestContext.Current.CancellationToken);
    }

    private static PluginRegistry Registry(IServiceProvider replica) => replica.GetRequiredService<PluginRegistry>();

    private void AddPluginTypes(IServiceCollection services)
    {
        var options = Options.Create(new PluginsOptions());
        var plugins = TestPluginRegistry.Of();
        var records = TestPluginRuntimeRecords.Create(plugins);
        var blocks = new WorkflowBlockRegistry([], [], true, NullLogger.Instance);
        var gate = new PluginTypeApplyGate();
        var alertSubscribers = new FakeAlertSubscriberSlots();
        services
            .AddSingleton(typeof(ILogger<>), typeof(NullLogger<>))
            .AddScoped(_ => TestDbContextFactory.Create(database, ensureFresh: false))
            .AddSingleton<EfPluginInstallationRecords>()
            .AddSingleton<SignalledInstallationRecords>()
            .AddSingleton<IPluginInstallationRecords>(provider => provider.GetRequiredService<SignalledInstallationRecords>())
            .AddSingleton(options)
            .AddSingleton<PluginDevelopmentDirectory>()
            .AddSingleton(new NativePluginCatalogue(HostRuntimeVersion.Current, options))
            .AddSingleton(InertPooledFactories.Create())
            .AddSingleton(plugins)
            .AddSingleton(records)
            .AddSingleton(gate)
            .AddSingleton<IAlertSubscriberWithdrawal>(alertSubscribers)
            .AddSingleton(new PooledPartsRegistrar(
                new PooledPartsDescriber(TestTypeRegistry.Create(), NullLogger.Instance), blocks, records,
                new FixedPoolAssignments(), alertSubscribers, gate, NullLogger<PooledPartsRegistrar>.Instance))
            .AddSingleton(TestBlockRetirements.Create(blocks, records, new TestBlockRetirements.ScriptedLiveRuns([]), clock, gate))
            .AddSingleton<IPooledTypeVerification>(InertTypeVerification.Instance)
            .AddSingleton(Substitute.For<IPooledTypeRelease>())
            .AddSingleton<FakePluginConfigView>()
            .AddSingleton<IConfigView<PluginConfig>>(provider => provider.GetRequiredService<FakePluginConfigView>())
            .AddSingleton<IPluginTypeView, PluginTypeView>()
            .AddHostedService<PluginTypeRefresher>();
    }

    private sealed class SignalledInstallationRecords(EfPluginInstallationRecords stored) : IPluginInstallationRecords
    {
        private readonly TaskCompletionSource firstRead = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task FirstRead => firstRead.Task;

        public async Task<IReadOnlyList<PluginInstallation>> ReadAllAsync(CancellationToken cancellationToken)
        {
            var installations = await stored.ReadAllAsync(cancellationToken);
            firstRead.TrySetResult();
            return installations;
        }

        public Task<PluginInstallation?> FindAsync(string pluginTypeId, CancellationToken cancellationToken) =>
            stored.FindAsync(pluginTypeId, cancellationToken);
    }
}
