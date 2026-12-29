using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Workflows.Reconciling;

internal sealed class PublishedWorkflowVersions
{
    private const int MaxRemembered = 1024;

    private readonly ConcurrentDictionary<Guid, WorkflowVersion> versions = new();

    public async Task<WorkflowVersion?> FindAsync(
        WorkflowDbContext workflowDb, Guid versionId, CancellationToken cancellationToken)
    {
        if (versions.TryGetValue(versionId, out var known)) return known;
        var version = await workflowDb.WorkflowVersions.AsNoTracking()
            .FirstOrDefaultAsync(row => row.Id == versionId, cancellationToken).ConfigureAwait(false);
        if (version is not { IsPublished: true }) return version;
        if (versions.Count >= MaxRemembered) versions.Clear();
        versions[versionId] = version;
        return version;
    }
}
