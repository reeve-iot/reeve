using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Configuration.Snapshots;

public interface IAppliedSnapshotActiveReader
{
    Task<AppliedSnapshotState> ReadAsync(IReadOnlyCollection<string> features, CancellationToken cancellationToken = default);
}

internal sealed class AppliedSnapshotActiveReader(
    IServiceProvider services,
    AppliedSnapshotBudget budget,
    TimeProvider time,
    ILogger<AppliedSnapshotActiveReader> logger) : IAppliedSnapshotActiveReader
{
    public async Task<AppliedSnapshotState> ReadAsync(IReadOnlyCollection<string> features, CancellationToken cancellationToken = default)
    {
        var loaders = features.Distinct(StringComparer.Ordinal)
            .Select(feature => services.GetRequiredKeyedService<IAppliedSnapshotLoader>(feature)).ToArray();
        await using var scope = services.CreateAsyncScope();
        return await AppliedSnapshotReconciler.InstallActiveAsync(
            scope.ServiceProvider.GetRequiredService<ReeveDbContext>(), loaders, budget, time, logger, cancellationToken).ConfigureAwait(false);
    }
}
