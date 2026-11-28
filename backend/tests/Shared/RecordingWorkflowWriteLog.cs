using System.Data.Common;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Reeve.Infrastructure.Automations.Seams;

namespace Reeve.Tests.Shared;

internal sealed class RecordingWorkflowWriteLog : IWorkflowWriteLog
{
    private readonly List<Call> calls = [];

    public IReadOnlyList<Call> Calls => calls;

    public List<Guid?> Deferred { get; } = [];

    public Task AppendBeforeCommitAsync(IDbContextTransaction committing, Guid? workflowId, CancellationToken cancellationToken)
    {
        var open = committing is not IInfrastructure<DbTransaction> relational || relational.Instance.Connection is not null;
        calls.Add(new Call(committing, workflowId, open));
        return Task.CompletedTask;
    }

    public void Defer(IDbContextTransaction outer, Guid? workflowId) => Deferred.Add(workflowId);

    internal sealed record Call(IDbContextTransaction Transaction, Guid? WorkflowId, bool StillOpen);
}
