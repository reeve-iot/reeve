using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Infrastructure.Workloads.HostSettings;

public interface IWorkloadSettingsRefresh
{
    Task RefreshAsync(CancellationToken cancellationToken = default);
}

public interface IWorkloadSettingsSnapshots
{
    Task<WorkloadSettingsSnapshot> SnapshotAsync(CancellationToken cancellationToken = default);
}

public sealed record WorkloadSettingsSnapshot(WorkloadOrchestratorSettings Library, GatewaySettingsRow Gateway);

public sealed class DatabaseWorkloadSettingsSource(IServiceScopeFactory scopeFactory)
    : IWorkloadOrchestratorSettingsSource, IWorkloadSettingsRefresh, IWorkloadSettingsSnapshots
{
    private readonly SemaphoreSlim loading = new(1, 1);
    private volatile WorkloadSettingsSnapshot? current;

    public WorkloadSettingsSnapshot? Loaded => current;

    public async ValueTask<WorkloadOrchestratorSettings> GetAsync(CancellationToken cancellationToken = default)
        => (await SnapshotAsync(cancellationToken).ConfigureAwait(false)).Library;

    public async Task<WorkloadSettingsSnapshot> SnapshotAsync(CancellationToken cancellationToken = default)
    {
        if (current is { } loaded)
        {
            return loaded;
        }

        await loading.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return current ??= await LoadAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            loading.Release();
        }
    }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        await loading.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            current = await LoadAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            loading.Release();
        }
    }

    private async Task<WorkloadSettingsSnapshot> LoadAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var stored = await scope.ServiceProvider.GetRequiredService<IWorkloadSettingsStore>()
            .LoadAsync(cancellationToken).ConfigureAwait(false);
        if (stored is null)
        {
            return new WorkloadSettingsSnapshot(new WorkloadOrchestratorSettings(), GatewaySettingsRow.Empty);
        }

        return new WorkloadSettingsSnapshot(GatewayUrlsInDocument.Strip(stored), GatewayUrlsInDocument.Read(stored));
    }
}
