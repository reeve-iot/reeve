using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration.Snapshots;
using Reeve.Infrastructure.Workloads.Managed;
using Reeve.Infrastructure.Workloads;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Manual;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class DockerSingleInstanceBootCheckTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);

    private readonly IWorkloadOrchestratorSettingsService settings = Substitute.For<IWorkloadOrchestratorSettingsService>();
    private readonly IWorkloadInstanceRepository repository = Substitute.For<IWorkloadInstanceRepository>();
    private readonly IAppliedSnapshotActiveReader reader = Substitute.For<IAppliedSnapshotActiveReader>();

    private Task EnforceAsync(bool clustered, WorkloadProviderId? selected, params WorkloadInstance[] rows)
        => EnforceAsync(clustered, selected, effective: null, rows);

    private Task EnforceAsync(bool clustered, WorkloadProviderId? selected, WorkloadProviderId? effective, params WorkloadInstance[] rows)
    {
        settings.GetAsync(Arg.Any<CancellationToken>()).Returns(new WorkloadOrchestratorSettingsResponse
        {
            Settings = new WorkloadOrchestratorSettings { Provider = selected },
            EffectiveProvider = effective ?? selected ?? ManualProvider.Id,
            AutoDetected = selected is null,
            Providers = [],
        });
        repository.ListAllAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>(rows));

        var services = new ServiceCollection();
        services.AddSingleton<IOwnershipCoordinationMode>(new Coordination(clustered));
        reader.ReadAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(new AppliedSnapshotState(new Dictionary<string, InstalledSnapshot>()));
        services.AddSingleton(reader);
        services.AddSingleton(Substitute.For<IManagedWorkloadSettings>());
        services.AddScoped(_ => settings);
        services.AddScoped(_ => repository);
        return DockerSingleInstanceBootCheck.EnforceAsync(services.BuildServiceProvider());
    }

    private static WorkloadInstance Row(WorkloadProviderId provider, bool frozen = false)
    {
        var row = WorkloadInstance.Create(Guid.NewGuid(), Guid.NewGuid(), "acme.zwave", "bridge", Now);
        row.SetProvider(provider, Now);
        row.TransitionTo(WorkloadInstanceState.Deploying, WorkloadStateReason.Provisioning, null, Now);
        row.TransitionTo(
            frozen ? WorkloadInstanceState.ExternallyManaged : WorkloadInstanceState.Healthy,
            frozen ? WorkloadStateReason.ExternalHealthObserved : WorkloadStateReason.HealthObserved,
            null,
            Now);
        return row;
    }

    [Fact]
    public async Task A_clustered_host_refuses_a_stored_docker_selection()
    {
        var act = () => EnforceAsync(clustered: true, DockerProvider.Id);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("single backend instance");
    }

    [Fact]
    public async Task A_clustered_host_refuses_when_auto_detect_resolves_to_docker()
    {
        var act = () => EnforceAsync(clustered: true, selected: null, effective: DockerProvider.Id);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("single backend instance");
    }

    [Fact]
    public async Task A_clustered_host_passes_when_auto_detect_resolves_to_another_provider()
    {
        var act = () => EnforceAsync(clustered: true, selected: null, effective: ManualProvider.Id);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_clustered_host_refuses_a_live_docker_row()
    {
        var act = () => EnforceAsync(clustered: true, selected: null, Row(DockerProvider.Id));

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task A_clustered_host_passes_when_the_only_docker_row_is_frozen()
    {
        var act = () => EnforceAsync(clustered: true, selected: null, Row(DockerProvider.Id, frozen: true));

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_single_backend_passes_and_reads_nothing()
    {
        var act = () => EnforceAsync(clustered: false, DockerProvider.Id, Row(DockerProvider.Id));

        await act.Should().NotThrowAsync();
        await settings.DidNotReceiveWithAnyArgs().GetAsync(default);
        await repository.DidNotReceiveWithAnyArgs().ListAllAsync(default);
        await reader.DidNotReceiveWithAnyArgs().ReadAsync(default!, default);
    }

    [Theory]
    [InlineData("kubernetes")]
    [InlineData("manual")]
    public async Task A_clustered_host_passes_on_kubernetes_or_manual(string provider)
    {
        var id = WorkloadProviderId.Parse(provider);

        var act = () => EnforceAsync(clustered: true, id, Row(id));

        await act.Should().NotThrowAsync();
    }

    private sealed class Coordination(bool clustered) : IOwnershipCoordinationMode
    {
        public bool IsClustered { get; } = clustered;
    }
}
