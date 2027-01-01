using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Auditing;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Application.Plugins;
using Reeve.Application.Versioning;
using Reeve.Application.Workloads;
using Reeve.Contracts;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Builds;
using Reeve.Infrastructure.Plugins.Operations;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Operations;

[Collection("InfrastructureIntegration")]
public sealed class PluginUpkeepAcrossReplicasTests : IAsyncLifetime
{
    private static readonly PluginOperationStart Install =
        new(PluginOperationKind.Install, "acme.matter", Guid.NewGuid(), null, "1.0.0", Guid.NewGuid());

    private readonly string database = Guid.NewGuid().ToString("n");
    private BackendTestCluster cluster = null!;

    public async ValueTask InitializeAsync()
    {
        await (await TestDbContextFactory.CreateAsync(database)).DisposeAsync();
        cluster = await BackendTestCluster.StartAsync(2, AddUpkeep);
    }

    public ValueTask DisposeAsync() => cluster.DisposeAsync();

    [Fact]
    public async Task After_a_replica_dies_in_an_install_the_type_can_be_installed_again()
    {
        var (survivor, lost) = (cluster.Silos[0], cluster.Silos[1]);
        await survivor.Grains.GetGrain<IPluginUpkeepGrain>(0).EnsureRunning();
        var interrupted = await Operations(lost).BeginAsync(Install, TestContext.Current.CancellationToken);

        await cluster.KillAsync(lost);
        await cluster.EnsureRunningAsync<IPluginUpkeepGrain>();

        await Spin.UntilAsync(async () => (await OpenAsync(survivor)).Count == 0, TimeSpan.FromMinutes(2));
        await using (var db = TestDbContextFactory.Create(database, ensureFresh: false))
        {
            var ended = await db.PluginOperations.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
            ended.Id.Should().Be(interrupted.Id);
            ended.Phase.Should().Be(PluginOperationPhase.Failed);
            ended.ReasonCode.Should().Be(PluginUpkeepOperations.InterruptedCode);
        }

        var again = await Operations(survivor).BeginAsync(Install, TestContext.Current.CancellationToken);
        (await OpenAsync(survivor)).Should().ContainSingle(operation => operation.Id == again.Id);
    }

    private static IPluginOperations Operations(ClusterSilo silo) => silo.Main.GetRequiredService<IPluginOperations>();

    private static Task<IReadOnlyList<Reeve.Domain.Entities.PluginOperation>> OpenAsync(ClusterSilo silo) =>
        Operations(silo).OpenAsync(TestContext.Current.CancellationToken);

    private void AddUpkeep(IServiceCollection services)
    {
        var keys = Substitute.For<ITrustedKeysSource>();
        keys.ReadAsync(Arg.Any<CancellationToken>()).Returns(TrustedKeysConfig.Empty);
        services
            .AddSingleton<IConfigView<UpkeepState>>(new ComputedConfigView<UpkeepState>(Stored))
            .AddSingleton<IConfigView<OpenAlertState>>(new SettableConfigView<OpenAlertState>())
            .AddSingleton<IConfigView<DeploymentState>>(new SettableConfigView<DeploymentState>())
            .AddSingleton<IFeatureConfig<TrustedKeysConfig>>(new TrustedKeysFeature())
            .AddScoped(_ => TestDbContextFactory.Create(database, ensureFresh: false))
            .AddSingleton(keys)
            .AddSingleton(Substitute.For<ITrustedKeysRevalidationLedger>())
            .AddSingleton(Substitute.For<IActivePluginUpdates>())
            .AddSingleton(Substitute.For<IDeploymentConsentStore>())
            .AddSingleton(Substitute.For<IWorkloadConsentEnforcer>())
            .AddSingleton(Substitute.For<IApplicationConsentEnforcer>())
            .AddSingleton(Substitute.For<IAuditWriter>())
            .AddSingleton(Substitute.For<IClusterBus>())
            .AddSingleton(Substitute.For<IPluginBuilds>())
            .AddSingleton(Substitute.For<IPluginSystemUserResolver>())
            .AddSingleton<IHostRuntimeVersion>(HostRuntimeVersion.Current)
            .AddSingleton<ISystemClock>(new Reeve.Infrastructure.Authentication.SystemClock())
            .AddSingleton<PluginPoolFollower>()
            .AddPluginOperations()
            .AddPluginUpkeep();
    }

    private UpkeepState Stored()
    {
        using var db = TestDbContextFactory.Create(database, ensureFresh: false);
        return UpkeepStates.Of(operationsOpen: db.PluginOperations.Any(operation => operation.FinishedUtc == null));
    }
}
