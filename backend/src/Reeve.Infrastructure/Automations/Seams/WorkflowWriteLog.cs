using Microsoft.EntityFrameworkCore.Storage;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;

namespace Reeve.Infrastructure.Automations.Seams;

public interface IWorkflowWriteLog
{
    Task AppendBeforeCommitAsync(IDbContextTransaction committing, Guid? workflowId, CancellationToken cancellationToken);

    void Defer(IDbContextTransaction outer, Guid? workflowId);
}

internal sealed class ChangeLogWorkflowWriteLog(IChangeLog changeLog) : IWorkflowWriteLog
{
    public Task AppendBeforeCommitAsync(IDbContextTransaction committing, Guid? workflowId, CancellationToken cancellationToken) =>
        ConfigWrite.AppendBeforeCommitAsync(committing, changeLog, [Entry(workflowId)], cancellationToken);

    public void Defer(IDbContextTransaction outer, Guid? workflowId) =>
        ConfigWrite.Defer(outer, [Entry(workflowId)]);

    private static ChangeEntry Entry(Guid? workflowId) => workflowId is { } id
        ? new ChangeEntry("workflow", id.ToString())
        : new ChangeEntry("workflow");
}
