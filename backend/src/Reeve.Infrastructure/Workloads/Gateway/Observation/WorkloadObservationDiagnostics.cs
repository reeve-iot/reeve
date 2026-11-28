using Microsoft.EntityFrameworkCore;
using Reeve.Application.Workloads;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

internal sealed class WorkloadObservationDiagnostics(
    ReeveDbContext dbContext,
    IWorkloadInstanceRepository instanceRepository,
    IWorkloadObservationViews views) : IWorkloadObservationDiagnostics
{
    internal const int Concurrency = 8;

    public async Task<IReadOnlyList<WorkloadObservationDiagnosticsResponse>> GetForDeviceSourceAsync(
        Guid deviceSourceId, CancellationToken cancellationToken)
    {
        var owner = await dbContext.DeviceSources
            .AsNoTracking()
            .Where(source => source.Id == deviceSourceId)
            .Select(source => (Guid?)source.PluginInstanceId)
            .SingleOrDefaultAsync(cancellationToken);
        if (owner is not { } pluginInstanceId) return [];

        var instances = await instanceRepository.ListByPluginInstanceAsync(pluginInstanceId, cancellationToken);
        var view = views.For(pluginInstanceId);
        var ordered = instances.OrderBy(instance => instance.WorkloadId, StringComparer.Ordinal).ToList();
        var rows = new WorkloadObservationDiagnosticsResponse[ordered.Count];
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = Concurrency, CancellationToken = cancellationToken };
        await Parallel.ForEachAsync(Enumerable.Range(0, ordered.Count), parallel, async (i, ct) =>
        {
            var instance = ordered[i];
            var freshness = await view.GetFreshnessAsync(instance.Id, ct);
            rows[i] = new WorkloadObservationDiagnosticsResponse(
                instance.Id,
                instance.WorkloadId,
                freshness.Availability.ToString(),
                freshness.Complete,
                freshness.BehindOwner is { } behind ? (long)behind.TotalMilliseconds : null,
                freshness.OwnerPaused);
        });

        return rows;
    }
}
