using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Editor;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Automations.Seams;

public sealed class ReeveWorkflowEditorTransaction(
    ReeveDbContext hostDb,
    WorkflowDbContext workflowDb,
    WorkflowWriteCompanionSlot companions) : IWorkflowEditorTransaction
{
    public bool JoinsAnotherTransaction => JoinsAnother(hostDb, workflowDb);

    internal static bool JoinsAnother(ReeveDbContext hostDb, WorkflowDbContext workflowDb) =>
        hostDb.Database.CurrentTransaction is not null || workflowDb.Database.CurrentTransaction is not null;

    public async Task<IWorkflowEditorTransactionScope> BeginAsync(WorkflowWriteIntent intent, CancellationToken cancellationToken = default)
    {
        var scope = await BeginAccompaniedAsync(intent, cancellationToken).ConfigureAwait(false);
        if (WorkflowFolderMetadata.FolderOf(intent.HostMetadata) is not { } folder)
            return scope;

        try
        {
            await AutomationFolderLock.TakeForWorkflowWriteAsync(workflowDb, folder, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await scope.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return scope;
    }

    public Task<IWorkflowEditorTransactionScope> BeginAsync(CancellationToken cancellationToken = default) =>
        BeginAccompaniedAsync(null, cancellationToken);

    private async Task<IWorkflowEditorTransactionScope> BeginAccompaniedAsync(
        WorkflowWriteIntent? intent, CancellationToken cancellationToken)
    {
        if (companions.Current is not { } companion || !companion.TakesPartIn(intent))
            return await JoinOrOwnAsync(cancellationToken).ConfigureAwait(false);

        var own = JoinsAnotherTransaction
            ? null
            : await hostDb.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        IWorkflowEditorTransactionScope? inner = null;
        try
        {
            inner = await JoinOrOwnAsync(cancellationToken).ConfigureAwait(false);
            var write = await companion.JoinAsync(cancellationToken).ConfigureAwait(false);
            return new AccompaniedScope(hostDb, workflowDb, own, inner, write);
        }
        catch
        {
            await EndAsync(hostDb, workflowDb, own, inner, committed: false).ConfigureAwait(false);
            throw;
        }
    }

    private static async ValueTask EndAsync(
        ReeveDbContext hostDb, WorkflowDbContext workflowDb, IDbContextTransaction? own,
        IWorkflowEditorTransactionScope? inner, bool committed)
    {
        try
        {
            if (inner is not null)
                await inner.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            if (own is not null)
            {
                await own.DisposeAsync().ConfigureAwait(false);
                if (!committed)
                {
                    hostDb.ChangeTracker.Clear();
                    workflowDb.ChangeTracker.Clear();
                }
            }
        }
    }

    private async Task<IWorkflowEditorTransactionScope> JoinOrOwnAsync(CancellationToken cancellationToken)
    {
        var outer = hostDb.Database.CurrentTransaction;
        if (outer is null)
        {
            if (workflowDb.Database.CurrentTransaction is not null)
                return JoinedScope.Instance;

            return new OwnedScope(
                workflowDb, await workflowDb.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false));
        }

        var hostConnection = hostDb.Database.GetDbConnection();
        var workflowConnection = workflowDb.Database.GetDbConnection();

        if (ReferenceEquals(hostConnection, workflowConnection))
        {
            if (workflowDb.Database.CurrentTransaction is not null)
                return JoinedScope.Instance;

            await workflowDb.Database.UseTransactionAsync(outer.GetDbTransaction(), cancellationToken)
                .ConfigureAwait(false);
            return new EnlistedScope(workflowDb);
        }

        var workflowConnectionString = workflowDb.Database.GetConnectionString();

        workflowDb.Database.SetDbConnection(hostConnection, contextOwnsConnection: false);
        try
        {
            await workflowDb.Database.UseTransactionAsync(outer.GetDbTransaction(), cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            await LeaveOuterTransactionAsync(workflowDb).ConfigureAwait(false);
            ReturnToOwnConnection(workflowDb, workflowConnectionString);
            throw;
        }

        return new BorrowedScope(workflowDb, workflowConnectionString);
    }

    private static async Task LeaveOuterTransactionAsync(WorkflowDbContext context)
    {
        try
        {
            await context.Database.UseTransactionAsync(null).ConfigureAwait(false);
        }
        finally
        {
            await context.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    private static void ReturnToOwnConnection(WorkflowDbContext context, string? connectionString)
    {
        context.Database.SetDbConnection(null, contextOwnsConnection: true);
        context.Database.SetConnectionString(connectionString);
    }

    private sealed class AccompaniedScope(
        ReeveDbContext hostDb,
        WorkflowDbContext workflowDb,
        IDbContextTransaction? own,
        IWorkflowEditorTransactionScope inner,
        Func<CancellationToken, Task> write) : IWorkflowEditorTransactionScope
    {
        private bool committed;

        public async Task CommitAsync(CancellationToken cancellationToken = default)
        {
            await write(cancellationToken).ConfigureAwait(false);
            await inner.CommitAsync(cancellationToken).ConfigureAwait(false);
            if (own is not null)
                await own.CommitAsync(cancellationToken).ConfigureAwait(false);
            committed = true;
        }

        public ValueTask DisposeAsync() => EndAsync(hostDb, workflowDb, own, inner, committed);
    }

    private sealed class OwnedScope(WorkflowDbContext context, IDbContextTransaction transaction)
        : IWorkflowEditorTransactionScope
    {
        private bool committed;

        public async Task CommitAsync(CancellationToken cancellationToken = default)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            committed = true;
        }

        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync().ConfigureAwait(false);

            if (!committed)
                context.ChangeTracker.Clear();
        }
    }

    private sealed class BorrowedScope(WorkflowDbContext context, string? originalConnectionString)
        : IWorkflowEditorTransactionScope
    {
        public Task CommitAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public async ValueTask DisposeAsync()
        {
            try
            {
                await LeaveOuterTransactionAsync(context).ConfigureAwait(false);
            }
            finally
            {
                ReturnToOwnConnection(context, originalConnectionString);
            }

            context.ChangeTracker.Clear();
        }
    }

    private sealed class EnlistedScope(WorkflowDbContext context) : IWorkflowEditorTransactionScope
    {
        public Task CommitAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public async ValueTask DisposeAsync()
        {
            await LeaveOuterTransactionAsync(context).ConfigureAwait(false);

            context.ChangeTracker.Clear();
        }
    }

    private sealed class JoinedScope : IWorkflowEditorTransactionScope
    {
        public static readonly JoinedScope Instance = new();

        public Task CommitAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
