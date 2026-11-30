using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration.Snapshots;
using Reeve.Infrastructure.Tests.Workloads.Managed;
using Reeve.Infrastructure.Workloads;
using Reeve.Infrastructure.Workloads.Managed;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Core;
using Reeve.Workloads.Providers.Docker;
using Xunit;
using static Reeve.Infrastructure.Tests.Workloads.HostSettings.WorkloadSettingsKit;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class DockerSingleInstanceBootCheckSnapshotTests
{
    private readonly IWorkloadInstanceRepository repository = Substitute.For<IWorkloadInstanceRepository>();
    private readonly IAppliedSnapshotActiveReader reader = Substitute.For<IAppliedSnapshotActiveReader>();
    private AppliedSnapshotState active = new(new Dictionary<string, InstalledSnapshot>());

    public DockerSingleInstanceBootCheckSnapshotTests()
    {
        reader.ReadAsync(
                Arg.Is<IReadOnlyCollection<string>>(features => features.Contains(FeatureKeys.WorkloadProviders) && features.Contains(FeatureKeys.WorkloadOrchestrator)),
                Arg.Any<CancellationToken>())
            .Returns(_ => active);
    }

    private async Task EnforceAsync(ManagedWorkloadKit kit, params WorkloadInstance[] rows)
    {
        kit.View.State = null;
        repository.ListAllAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>(rows));
        var services = new ServiceCollection();
        services.AddSingleton<IOwnershipCoordinationMode>(new Clustered());
        services.AddSingleton(reader);
        services.AddSingleton<IManagedWorkloadSettings>(kit.Source);
        services.AddScoped<IWorkloadOrchestratorSettingsService>(_ => new WorkloadOrchestratorSettingsService(kit.Source, Rules(), Catalog(), [], []));
        services.AddScoped(_ => repository);
        await DockerSingleInstanceBootCheck.EnforceAsync(services.BuildServiceProvider());
    }

    private void Activate(string feature, object? record, string? problem = null) =>
        active = new AppliedSnapshotState(new Dictionary<string, InstalledSnapshot>(active.Features)
        {
            [feature] = new InstalledSnapshot(feature, 1, "sha-1", record, [], problem),
        });

    private static async Task<ManagedWorkloadKit> KitAsync(string rowsProvider, bool declared = true)
    {
        var kit = new ManagedWorkloadKit(providersManaged: declared, orchestratorManaged: declared);
        await kit.StoreRowsAsync(Installation() with { Provider = Reeve.Workloads.Abstractions.Contracts.WorkloadProviderId.Parse(rowsProvider) });
        return kit;
    }

    [Fact]
    public async Task A_clustered_replica_that_declares_the_workload_settings_boots_on_version_0_before_its_snapshots_load()
    {
        var kit = await KitAsync("kubernetes");

        var act = () => EnforceAsync(kit);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_clustered_replica_whose_version_0_rows_select_docker_is_refused_although_it_declares_another_provider()
    {
        var kit = await KitAsync("docker");

        var act = () => EnforceAsync(kit);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("single backend instance");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_active_snapshot_is_judged_instead_of_the_rows_whether_or_not_this_replica_still_declares_it(bool declared)
    {
        var kubernetesOverDockerRows = await KitAsync("docker", declared);
        Activate(FeatureKeys.WorkloadOrchestrator, ManagedWorkloadKit.Selection("kubernetes"));

        var passes = () => EnforceAsync(kubernetesOverDockerRows);

        await passes.Should().NotThrowAsync();

        var dockerOverKubernetesRows = await KitAsync("kubernetes", declared);
        Activate(FeatureKeys.WorkloadOrchestrator, ManagedWorkloadKit.Selection("docker"));

        var refused = () => EnforceAsync(dockerOverKubernetesRows);

        (await refused.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("single backend instance");
    }

    [Fact]
    public async Task An_active_snapshot_this_replica_cannot_serve_does_not_stop_the_boot_while_bound_docker_workloads_still_do()
    {
        var kit = await KitAsync("docker");
        Activate(FeatureKeys.WorkloadOrchestrator, null, problem: "a reference does not resolve");

        var boots = () => EnforceAsync(kit);
        var refused = () => EnforceAsync(kit, InstanceOn(DockerProvider.Id));

        await boots.Should().NotThrowAsync();
        await refused.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task The_snapshots_served_for_the_check_do_not_outlive_it()
    {
        var kit = await KitAsync("kubernetes");
        Activate(FeatureKeys.WorkloadOrchestrator, ManagedWorkloadKit.Selection("kubernetes"));

        await EnforceAsync(kit);

        var read = async () => await kit.Source.GetAsync();
        await read.Should().ThrowAsync<ManagedWorkloadSettingsNotServedException>();
    }

    private sealed class Clustered : IOwnershipCoordinationMode
    {
        public bool IsClustered => true;
    }
}
