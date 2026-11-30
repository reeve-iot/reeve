using System.Text.Json;
using AwesomeAssertions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;
using Reeve.Infrastructure.Workloads.HostSettings;
using Xunit;
using static Reeve.Infrastructure.IntegrationTests.Workloads.HostSettings.HostSettingsHarness;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.HostSettings;

[Collection("InfrastructureIntegration")]
public sealed class ManagedPartsTests
{
    [Fact]
    public async Task Saving_only_the_selection_leaves_the_providers_row_as_it_was()
    {
        await using var db = await TestDbContextFactory.CreateAsync("workload_parts_selection");
        var harness = new HostSettingsHarness(db);
        await harness.Store.SaveAsync(Installation());
        var withoutProviders = Installation(provider: "manual") with { Providers = new Dictionary<WorkloadProviderId, JsonElement>() };

        await harness.Store.SaveAsync(withoutProviders, WorkloadSettingsParts.Selection);

        var loaded = (await harness.Store.LoadAsync())!;
        loaded.Provider.Should().Be(ManualProvider.Id);
        loaded.Providers.Keys.Should().BeEquivalentTo([DockerProvider.Id, KubernetesProvider.Id]);
    }
}
