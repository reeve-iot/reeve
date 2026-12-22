using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Infrastructure.Workloads.Managed;
using Reeve.Workloads.Providers.Manual;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.HostSettings;

[Collection("InfrastructureIntegration")]
public sealed class DeclaredWorkloadSettingsGrainTests
{
    [Fact]
    public async Task The_declaration_is_in_the_rows_once_the_singleton_has_started()
    {
        await using var db = await TestDbContextFactory.CreateAsync("declared_workloads_grain");
        var harness = new HostSettingsHarness(
            db, TestDbContextFactory.DataProtectionProvider, new ManagedWorkloadSettings(ProvidersManaged: true, OrchestratorManaged: true));
        harness.UseRealJudge();
        var writer = harness.DeclaredWriter(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Managed:WorkloadProviders:Manual:ExternalGatewayUrl"] = "wss://reeve.example.test",
            ["Managed:WorkloadOrchestrator:Provider"] = "manual",
        }).Build());
        await using var cluster = await BackendTestCluster.StartAsync(
            1,
            new SiloSetup
            {
                Services = services =>
                {
                    services.AddSingleton(writer);
                    services.AddBackendSiloService<DeclaredWorkloadSettingsWriter>();
                },
                GrainAssemblies = [typeof(DeclaredWorkloadSettingsGrain).Assembly],
            });
        var singleton = cluster.Silos[0].Grains.GetGrain<IDeclaredWorkloadSettingsGrain>(0);

        await singleton.EnsureRunning();
        await Spin.UntilAsync(
            async () => (await singleton.Report()).Single(work => work.Name == DeclaredWorkloadSettingsGrain.Apply) is { LastSuccess: not null },
            TimeSpan.FromMinutes(1),
            "the declaration was never applied");

        var stored = (await harness.Store.LoadAsync())!;
        stored.Provider.Should().Be(ManualProvider.Id);
        stored.ConfiguredProviders.Should().Equal(ManualProvider.Id);
    }
}
