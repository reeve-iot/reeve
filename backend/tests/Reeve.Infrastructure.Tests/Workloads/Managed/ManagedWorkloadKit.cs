using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Configuration.Snapshots;
using Reeve.Infrastructure.Tests.Configuration.Snapshots;
using Reeve.Infrastructure.Workloads.HostSettings;
using Reeve.Infrastructure.Workloads.Managed;
using Reeve.Workloads.Abstractions.Contracts;
using static Reeve.Infrastructure.Tests.Workloads.HostSettings.WorkloadSettingsKit;

namespace Reeve.Infrastructure.Tests.Workloads.Managed;

internal sealed class ManagedWorkloadKit
{
    public IWorkloadSettingsStore Store { get; } = Substitute.For<IWorkloadSettingsStore>();

    public AppliedSnapshotView View { get; } = new();

    public DatabaseWorkloadSettingsSource Rows { get; }

    public ManagedWorkloadSettingsSource Source { get; }

    public AppliedSnapshotState Active { get; set; } = new(new Dictionary<string, InstalledSnapshot>());

    public IAppliedSnapshotActiveReader ActiveReader { get; } = Substitute.For<IAppliedSnapshotActiveReader>();

    public AppliedSnapshotUnmanageProgress Unmanage { get; } = new();

    public ManagedWorkloadKit(bool providersManaged = true, bool orchestratorManaged = true, bool unmanageEnded = true)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => Store);
        Rows = new DatabaseWorkloadSettingsSource(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());
        ActiveReader.ReadAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns(_ => Active);
        if (unmanageEnded) Unmanage.MarkEnded();
        Source = new ManagedWorkloadSettingsSource(Rows, () => View, ActiveReader, Unmanage, providersManaged, orchestratorManaged);
    }

    public static AppliedSnapshotState Holding(string feature, object? record, string? problem = null, int version = 1) =>
        new(new Dictionary<string, InstalledSnapshot> { [feature] = new(feature, version, $"sha-{version}", record, [], problem) });

    public async Task StoreRowsAsync(WorkloadOrchestratorSettings document)
    {
        Store.LoadAsync(Arg.Any<CancellationToken>()).Returns(document);
        await Rows.RefreshAsync();
    }

    public void Serve(string feature, object? record, string? problem = null, int version = 1) =>
        View.State = new AppliedSnapshotState(new Dictionary<string, InstalledSnapshot>(View.State!.Features)
        {
            [feature] = new InstalledSnapshot(feature, version, $"sha-{version}", record, [], problem),
        });

    public static DeclaredWorkloadProviders Providers(string gatewayUrl = "ws://docker.test", string? socket = null) => new()
    {
        Docker = new DeclaredDockerProvider { GatewayUrl = gatewayUrl, SocketUri = socket },
        Kubernetes = new DeclaredKubernetesProvider { Namespace = "reeve", ConnectionMode = DeclaredKubernetesConnectionMode.InCluster },
    };

    public static DeclaredWorkloadOrchestrator Selection(string provider = "kubernetes", bool allowUnpinned = true) => new()
    {
        Provider = provider,
        AllowUnpinnedImages = allowUnpinned,
    };

    public static FakeTimeProvider Clock() => new();
}
