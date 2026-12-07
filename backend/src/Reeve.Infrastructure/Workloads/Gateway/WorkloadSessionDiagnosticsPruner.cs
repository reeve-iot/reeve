using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Workloads.Gateway;

public sealed partial class WorkloadSessionDiagnosticsPruner(
    IServiceScopeFactory scopeFactory,
    KnownWorkloadInstanceIds known,
    TimeProvider time,
    ILogger<WorkloadSessionDiagnosticsPruner> logger) : IWorkloadSessionDiagnosticsPruner
{
    internal static readonly TimeSpan Grace = TimeSpan.FromMinutes(5);

    public async Task<int> PruneAsync(CancellationToken cancellationToken)
    {
        try
        {
            var ids = (await known.ReadAsync(cancellationToken).ConfigureAwait(false)).ToArray();
            var cutoff = time.GetUtcNow() - Grace;
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var removed = await db.WorkloadSessionDiagnostics
                .Where(row => row.UpdatedAtUtc < cutoff && !ids.Contains(row.InstanceId))
                .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
            if (removed > 0)
            {
                LogDiagnosticsRowsPruned(logger, removed);
            }

            return removed;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Workload session diagnostics pruning failed; the next pass retries.");
            return 0;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Removed {Count} workload session diagnostics rows of instances that no longer exist.")]
    private static partial void LogDiagnosticsRowsPruned(ILogger logger, int count);
}
