using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Auditing;
using Reeve.Application.Common;
using Reeve.Application.Workflows;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Workflows;

public sealed partial class WorkflowExecutionStateStore(
    IServiceScopeFactory scopeFactory,
    ILogger<WorkflowExecutionStateStore> logger) : IWorkflowExecutionStateStore, IWorkflowRunStateStore
{
    private const int MaxPageSize = 500;

    internal static readonly TimeSpan AbandonedAfter = TimeSpan.FromMinutes(5);

    public async Task<Guid> BeginAsync(
        Guid workflowId,
        int workflowVersion,
        string variablesJson,
        string? triggerSource,
        string? ownedByReplicaId,
        string? pinnedVersionsJson = null,
        Guid? parentExecutionId = null,
        CancellationToken cancellationToken = default)
    {
        var executionId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        var entity = new WorkflowExecutionState(
            executionId,
            workflowId,
            workflowVersion,
            nameof(WorkflowExecutionStateStatus.Running),
            variablesJson,
            triggerSource,
            ownedByReplicaId,
            now,
            pinnedVersionsJson,
            parentExecutionId);

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
        db.WorkflowExecutionStates.Add(entity);
        await db.SaveChangesAsync(cancellationToken);

        LogExecutionStarted(logger, executionId, workflowId, workflowVersion, triggerSource ?? "unknown");

        return executionId;
    }

    public async Task TransitionAsync(TransitionRequest request, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var fromStatusStr = request.FromStatus.ToString();
        var toStatusStr = request.ToStatus.ToString();

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();

        var expectedOwner = request.ExpectedOwnedByReplicaId;
        var expectedPath = request.ExpectedCurrentBlockPath;
        var expectedKey = request.ExpectedWaitForEventKey;
        var expectedVersion = request.ExpectedVersion;
        var affected = await db.WorkflowExecutionStates
            .Where(e => e.ExecutionId == request.ExecutionId
                        && e.Status == fromStatusStr
                        && (expectedOwner == null || e.OwnedByReplicaId == expectedOwner)
                        && (expectedPath == null || e.CurrentBlockPath == expectedPath)
                        && (expectedKey == null || e.WaitForEventKey == expectedKey)
                        && (expectedVersion == null || e.Version == expectedVersion))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(e => e.Status, toStatusStr)
                .SetProperty(e => e.CurrentBlockPath, request.CurrentBlockPath)
                .SetProperty(e => e.VariablesJson, request.VariablesJson)
                .SetProperty(e => e.WaitUntilUtc, request.WaitUntilUtc)
                .SetProperty(e => e.WaitForEventKey, request.WaitForEventKey)
                .SetProperty(e => e.OwnedByReplicaId, request.OwnedByReplicaId)
                .SetProperty(e => e.LastTransitionUtc, now)
                .SetProperty(e => e.Version, e => e.Version + 1),
            cancellationToken);

        if (affected == 0)
        {
            var current = await db.WorkflowExecutionStates
                .AsNoTracking()
                .Where(e => e.ExecutionId == request.ExecutionId)
                .Select(e => e.Status)
                .FirstOrDefaultAsync(cancellationToken);

            throw new StateMismatchException(request.ExecutionId, request.FromStatus, current ?? "not_found");
        }

        LogExecutionTransitioned(logger, request.ExecutionId, fromStatusStr, toStatusStr, request.CurrentBlockPath);
    }

    public async Task CompleteAsync(
        Guid executionId,
        WorkflowExecutionStateStatus terminalStatus,
        string? failureReason = null,
        int? expectedVersion = null,
        CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var toStatusStr = terminalStatus.ToString();

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();

        var affected = await db.WorkflowExecutionStates
            .Where(e => e.ExecutionId == executionId
                        && e.Status != nameof(WorkflowExecutionStateStatus.Completed)
                        && e.Status != nameof(WorkflowExecutionStateStatus.Failed)
                        && e.Status != nameof(WorkflowExecutionStateStatus.Cancelled)
                        && (expectedVersion == null || e.Version == expectedVersion))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(e => e.Status, toStatusStr)
                .SetProperty(e => e.CompletedAtUtc, now)
                .SetProperty(e => e.LastTransitionUtc, now)
                .SetProperty(e => e.FailureReason, failureReason)
                .SetProperty(e => e.Version, e => e.Version + 1),
            cancellationToken);

        if (affected == 0)
        {
            var current = await db.WorkflowExecutionStates
                .AsNoTracking()
                .Where(e => e.ExecutionId == executionId)
                .Select(e => e.Status)
                .FirstOrDefaultAsync(cancellationToken);
            throw new StateMismatchException(executionId, WorkflowExecutionStateStatus.Running, current ?? "not_found");
        }

        await AuditFailureAsync(executionId, terminalStatus == WorkflowExecutionStateStatus.Failed, toStatusStr, failureReason, cancellationToken);

        LogExecutionCompleted(logger, executionId, toStatusStr, failureReason ?? "n/a");
    }

    public async Task<bool> RenewClaimAsync(
        Guid executionId, string replicaId, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();

        var affected = await db.WorkflowExecutionStates
            .Where(e => e.ExecutionId == executionId
                        && e.OwnedByReplicaId == replicaId
                        && e.Status != nameof(WorkflowExecutionStateStatus.Completed)
                        && e.Status != nameof(WorkflowExecutionStateStatus.Failed)
                        && e.Status != nameof(WorkflowExecutionStateStatus.Cancelled)
                        && e.Status != nameof(WorkflowExecutionStateStatus.Suspended))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(e => e.LastTransitionUtc, now),
            cancellationToken);

        return affected > 0;
    }

    public async Task<bool> CompleteIfOwnedAsync(
        Guid executionId,
        string replicaId,
        WorkflowExecutionStateStatus terminalStatus,
        string? failureReason = null,
        CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var toStatusStr = terminalStatus.ToString();

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();

        var affected = await db.WorkflowExecutionStates
            .Where(e => e.ExecutionId == executionId
                        && e.OwnedByReplicaId == replicaId
                        && e.Status != nameof(WorkflowExecutionStateStatus.Completed)
                        && e.Status != nameof(WorkflowExecutionStateStatus.Failed)
                        && e.Status != nameof(WorkflowExecutionStateStatus.Cancelled))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(e => e.Status, toStatusStr)
                .SetProperty(e => e.CompletedAtUtc, now)
                .SetProperty(e => e.LastTransitionUtc, now)
                .SetProperty(e => e.FailureReason, failureReason)
                .SetProperty(e => e.Version, e => e.Version + 1),
            cancellationToken);

        if (affected == 0)
            return false;

        await AuditFailureAsync(executionId, terminalStatus == WorkflowExecutionStateStatus.Failed, toStatusStr, failureReason, cancellationToken);

        LogExecutionCompleted(logger, executionId, toStatusStr, failureReason ?? "n/a");

        return true;
    }

    public async Task<WorkflowExecutionStateRow?> GetByIdAsync(Guid executionId, CancellationToken cancellationToken = default)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();

        var entity = await db.WorkflowExecutionStates
            .AsNoTracking()
            .FirstOrDefaultAsync(e => e.ExecutionId == executionId, cancellationToken);

        return entity == null ? null : MapToRow(entity);
    }

    public async Task<IReadOnlyList<Guid>> ListChildrenAsync(
        IReadOnlyCollection<Guid> parentExecutionIds,
        IReadOnlyCollection<WorkflowExecutionStateStatus> statuses,
        CancellationToken cancellationToken = default)
    {
        if (parentExecutionIds.Count == 0 || statuses.Count == 0)
            return [];

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
        var parents = parentExecutionIds.ToArray();
        var statusStrings = statuses.Select(s => s.ToString()).ToArray();

        return await db.WorkflowExecutionStates.AsNoTracking()
            .Where(e => e.ParentExecutionId != null && parents.Contains(e.ParentExecutionId.Value)
                        && statusStrings.Contains(e.Status))
            .Select(e => e.ExecutionId)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<WorkflowExecutionStateRow>> ListAsync(
        Guid? workflowId = null,
        WorkflowExecutionStateStatus[]? statusFilter = null,
        DateTimeOffset? fromUtc = null,
        DateTimeOffset? toUtc = null,
        int page = 1,
        int pageSize = 50,
        IReadOnlyCollection<Guid>? executionIds = null,
        CancellationToken cancellationToken = default)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();

        var query = db.WorkflowExecutionStates.AsNoTracking();

        if (executionIds is not null)
        {
            var ids = executionIds.ToArray();
            query = query.Where(e => ids.Contains(e.ExecutionId));
        }

        if (workflowId.HasValue)
            query = query.Where(e => e.WorkflowId == workflowId.Value);

        if (statusFilter is { Length: > 0 })
        {
            var statusStrings = statusFilter.Select(s => s.ToString()).ToList();
            query = query.Where(e => statusStrings.Contains(e.Status));
        }

        if (fromUtc.HasValue)
            query = query.Where(e => e.StartedAtUtc >= fromUtc.Value);

        if (toUtc.HasValue)
            query = query.Where(e => e.StartedAtUtc <= toUtc.Value);

        var rows = await query
            .OrderByDescending(e => e.StartedAtUtc)
            .ThenByDescending(e => e.ExecutionId)
            .ApplyPage(page, pageSize, MaxPageSize)
            .ToListAsync(cancellationToken);

        return rows.Select(MapToRow).ToList();
    }

    private static WorkflowExecutionStateRow MapToRow(WorkflowExecutionState e)
    {
        var status = Enum.TryParse<WorkflowExecutionStateStatus>(e.Status, out var parsedStatus) ? parsedStatus : default;
        return new WorkflowExecutionStateRow
        {
            ExecutionId = e.ExecutionId,
            WorkflowId = e.WorkflowId,
            WorkflowVersion = e.WorkflowVersion,
            Status = status,
            CurrentBlockPath = e.CurrentBlockPath,
            VariablesJson = e.VariablesJson,
            WaitUntilUtc = e.WaitUntilUtc,
            WaitForEventKey = e.WaitForEventKey,
            OwnedByReplicaId = e.OwnedByReplicaId,
            LastTransitionUtc = e.LastTransitionUtc,
            StartedAtUtc = e.StartedAtUtc,
            CompletedAtUtc = e.CompletedAtUtc,
            FailureReason = e.FailureReason,
            TriggerSource = e.TriggerSource,
            Version = e.Version,
            PinnedVersionsJson = e.PinnedVersionsJson,
            ParentExecutionId = e.ParentExecutionId
        };
    }

    Task<Guid> IWorkflowRunStateStore.BeginAsync(WorkflowRunStateBegin request, CancellationToken cancellationToken) =>
        BeginAsync(
            request.WorkflowId,
            request.WorkflowVersion,
            request.VariablesJson,
            request.TriggerSource,
            request.OwnedByReplicaId,
            request.PinnedVersionsJson,
            request.ParentExecutionId,
            cancellationToken);

    async Task<WorkflowRunStateRow?> IWorkflowRunStateStore.GetAsync(Guid executionId, CancellationToken cancellationToken)
    {
        var row = await GetByIdAsync(executionId, cancellationToken).ConfigureAwait(false);
        return row == null ? null : new WorkflowRunStateRow
        {
            ExecutionId = row.ExecutionId,
            WorkflowId = row.WorkflowId,
            Status = ToLibrary(row.Status),
            WorkflowVersion = row.WorkflowVersion,
            CurrentBlockPath = row.CurrentBlockPath,
            VariablesJson = row.VariablesJson,
            WaitUntilUtc = row.WaitUntilUtc,
            OwnedByReplicaId = row.OwnedByReplicaId,
            LastTransitionUtc = row.LastTransitionUtc,
            PinnedVersionsJson = row.PinnedVersionsJson,
            ParentExecutionId = row.ParentExecutionId,
            FailureReason = row.FailureReason,
            WaitForEventKey = row.WaitForEventKey,
            Version = row.Version
        };
    }

    async Task<bool> IWorkflowRunStateStore.TransitionAsync(
        WorkflowRunStateTransition request, CancellationToken cancellationToken)
    {
        try
        {
            await TransitionAsync(new TransitionRequest
            {
                ExecutionId = request.ExecutionId,
                FromStatus = ToReeve(request.FromStatus),
                ToStatus = ToReeve(request.ToStatus),
                CurrentBlockPath = request.CurrentBlockPath,
                VariablesJson = request.VariablesJson,
                WaitUntilUtc = request.WaitUntilUtc,
                WaitForEventKey = request.WaitForEventKey,
                OwnedByReplicaId = request.OwnedByReplicaId,
                ExpectedOwnedByReplicaId = request.ExpectedOwnedByReplicaId,
                ExpectedCurrentBlockPath = request.ExpectedCurrentBlockPath,
                ExpectedWaitForEventKey = request.ExpectedWaitForEventKey,
                ExpectedVersion = request.ExpectedVersion
            }, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (StateMismatchException)
        {
            return false;
        }
    }

    async Task<bool> IWorkflowRunStateStore.CompleteAsync(
        Guid executionId, WorkflowRunStateStatus terminalStatus, string? failureReason, CancellationToken cancellationToken)
    {
        try
        {
            await CompleteAsync(executionId, ToReeve(terminalStatus), failureReason, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return true;
        }
        catch (StateMismatchException)
        {
            return false;
        }
    }

    async Task<bool> IWorkflowRunStateStore.CompleteIfOwnedAsync(
        Guid executionId, string? ownedByReplicaId, WorkflowRunStateStatus terminalStatus, string? failureReason,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var toStatusStr = ToReeve(terminalStatus).ToString();

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();

        var affected = await db.WorkflowExecutionStates
            .Where(e => e.ExecutionId == executionId
                        && e.OwnedByReplicaId == ownedByReplicaId
                        && e.Status != nameof(WorkflowExecutionStateStatus.Completed)
                        && e.Status != nameof(WorkflowExecutionStateStatus.Failed)
                        && e.Status != nameof(WorkflowExecutionStateStatus.Cancelled))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(e => e.Status, toStatusStr)
                .SetProperty(e => e.CompletedAtUtc, now)
                .SetProperty(e => e.LastTransitionUtc, now)
                .SetProperty(e => e.FailureReason, failureReason)
                .SetProperty(e => e.Version, e => e.Version + 1),
            cancellationToken).ConfigureAwait(false);

        if (affected == 0)
            return false;

        await AuditFailureAsync(executionId, terminalStatus == WorkflowRunStateStatus.Failed, toStatusStr, failureReason, cancellationToken).ConfigureAwait(false);

        return true;
    }

    async Task<WorkflowRunStatePage> IWorkflowRunStateStore.ListByWorkflowAsync(
        Guid workflowId, WorkflowRunStatePageRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Limit < 1 || request.Limit > WorkflowRunStatePageRequest.MaxLimit)
            throw new ArgumentOutOfRangeException(
                nameof(request), request.Limit,
                $"A page holds between 1 and {WorkflowRunStatePageRequest.MaxLimit} runs.");

        var cursor = RunPageCursor.Read(request.After);

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();

        var query = db.WorkflowExecutionStates.AsNoTracking().Where(e => e.WorkflowId == workflowId);

        if (request.Statuses is { Count: > 0 } statuses)
        {
            var wanted = statuses.Select(s => ToReeve(s).ToString()).Distinct().ToArray();
            query = query.Where(e => wanted.Contains(e.Status));
        }

        if (cursor is { } from)
        {
            var edge = from.StartedAtUtc;
            query = query.Where(e => e.StartedAtUtc <= edge);
        }

        var taken = await query
            .OrderByDescending(e => e.StartedAtUtc)
            .ThenByDescending(e => e.ExecutionId)
            .Skip(cursor?.Delivered ?? 0)
            .Take(request.Limit + 1)
            .Select(e => new RunListRow(
                e.ExecutionId, e.WorkflowId, e.Status, e.WorkflowVersion, e.CurrentBlockPath,
                e.OwnedByReplicaId, e.StartedAtUtc, e.CompletedAtUtc, e.FailureReason))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (taken.Count <= request.Limit)
            return new WorkflowRunStatePage([.. taken.Select(Summarise)], null);

        var rows = taken.Take(request.Limit).ToList();
        var last = rows[^1].StartedAtUtc;
        var delivered = rows.Count(row => row.StartedAtUtc == last);
        if (cursor is { } previous && previous.StartedAtUtc == last)
            delivered += previous.Delivered;

        return new WorkflowRunStatePage([.. rows.Select(Summarise)], RunPageCursor.Write(last, delivered));
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Execution {ExecutionId} transitioned {From} -> {To} at block '{Block}'")]
    private static partial void LogExecutionTransitioned(ILogger logger, Guid executionId, string from, string to, string? block);

    [LoggerMessage(Level = LogLevel.Information, Message = "Execution {ExecutionId} completed with status {Status}. Reason: {Reason}")]
    private static partial void LogExecutionCompleted(ILogger logger, Guid executionId, string status, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Workflow execution {ExecutionId} started for workflow {WorkflowId} (version {Version}, trigger={TriggerSource})")]
    private static partial void LogExecutionStarted(ILogger logger, Guid executionId, Guid workflowId, int version, string triggerSource);

    private sealed record RunListRow(
        Guid ExecutionId, Guid WorkflowId, string Status, int WorkflowVersion, string? CurrentBlockPath,
        string? OwnedByReplicaId, DateTimeOffset StartedAtUtc, DateTimeOffset? CompletedAtUtc,
        string? FailureReason);

    private static WorkflowRunStateSummary Summarise(RunListRow row) => new()
    {
        ExecutionId = row.ExecutionId,
        WorkflowId = row.WorkflowId,
        Status = ToLibrary(Enum.Parse<WorkflowExecutionStateStatus>(row.Status)),
        WorkflowVersion = row.WorkflowVersion,
        CurrentBlockPath = row.CurrentBlockPath,
        OwnedByReplicaId = row.OwnedByReplicaId,
        StartedAtUtc = row.StartedAtUtc,
        CompletedAtUtc = row.CompletedAtUtc,
        FailureReason = row.FailureReason
    };

    private static class RunPageCursor
    {
        private const int MaxLength = 64;

        internal readonly record struct Position(DateTimeOffset StartedAtUtc, int Delivered);

        internal static string Write(DateTimeOffset startedAtUtc, int delivered)
        {
            Span<byte> payload = stackalloc byte[12];
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(payload, startedAtUtc.UtcTicks);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(payload[8..], delivered);
            return Convert.ToBase64String(payload);
        }

        internal static Position? Read(string? cursor)
        {
            if (string.IsNullOrEmpty(cursor))
                return null;
            if (cursor.Length > MaxLength)
                throw Refuse($"it is {cursor.Length} characters and no cursor this store issues is over {MaxLength}");

            Span<byte> decoded = stackalloc byte[MaxLength / 4 * 3];
            if (!Convert.TryFromBase64String(cursor, decoded, out var written))
                throw Refuse("it is not base64");
            if (written != 12)
                throw Refuse($"it decodes to {written} bytes and this store issues 12");

            var ticks = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(decoded);
            if (ticks < DateTimeOffset.MinValue.UtcTicks || ticks > DateTimeOffset.MaxValue.UtcTicks)
                throw Refuse("the instant in it is not a time");
            var delivered = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(decoded[8..]);
            if (delivered < 0)
                throw Refuse("it claims a negative number of rows already delivered");

            return new Position(new DateTimeOffset(ticks, TimeSpan.Zero), delivered);
        }

        private static ArgumentException Refuse(string because) =>
            new($"That page cursor was not issued by this store: {because}.");
    }

    private static WorkflowExecutionStateStatus ToReeve(WorkflowRunStateStatus status) => status switch
    {
        WorkflowRunStateStatus.Pending => WorkflowExecutionStateStatus.Pending,
        WorkflowRunStateStatus.Running => WorkflowExecutionStateStatus.Running,
        WorkflowRunStateStatus.Sleeping => WorkflowExecutionStateStatus.Sleeping,
        WorkflowRunStateStatus.Waiting => WorkflowExecutionStateStatus.Waiting,
        WorkflowRunStateStatus.Completed => WorkflowExecutionStateStatus.Completed,
        WorkflowRunStateStatus.Failed => WorkflowExecutionStateStatus.Failed,
        WorkflowRunStateStatus.Cancelled => WorkflowExecutionStateStatus.Cancelled,
        WorkflowRunStateStatus.Suspended => WorkflowExecutionStateStatus.Suspended,
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unmapped run state.")
    };

    private static WorkflowRunStateStatus ToLibrary(WorkflowExecutionStateStatus status) => status switch
    {
        WorkflowExecutionStateStatus.Pending => WorkflowRunStateStatus.Pending,
        WorkflowExecutionStateStatus.Running => WorkflowRunStateStatus.Running,
        WorkflowExecutionStateStatus.Sleeping => WorkflowRunStateStatus.Sleeping,
        WorkflowExecutionStateStatus.Waiting => WorkflowRunStateStatus.Waiting,
        WorkflowExecutionStateStatus.Completed => WorkflowRunStateStatus.Completed,
        WorkflowExecutionStateStatus.Failed => WorkflowRunStateStatus.Failed,
        WorkflowExecutionStateStatus.Cancelled => WorkflowRunStateStatus.Cancelled,
        WorkflowExecutionStateStatus.Suspended => WorkflowRunStateStatus.Suspended,
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unmapped run state.")
    };

    private Task AuditFailureAsync(
        Guid executionId, bool failed, string status, string? failureReason, CancellationToken cancellationToken) =>
        failed
            ? WriteAuditAsync(
                executionId, "workflow.execution.failed",
                new { ExecutionId = executionId, Status = status, FailureReason = failureReason },
                cancellationToken)
            : Task.CompletedTask;

    private async Task WriteAuditAsync(
        Guid executionId,
        string action,
        object metadata,
        CancellationToken cancellationToken)
    {
        try
        {
            using var auditScope = scopeFactory.CreateScope();
            var auditWriter = auditScope.ServiceProvider.GetRequiredService<IAuditWriter>();
            var entry = new Reeve.Application.Auditing.AuditEntry(
                ActorUserId: null,
                Action: action,
                EntityType: "WorkflowExecution",
                EntityId: executionId,
                Metadata: metadata);
            await auditWriter.WriteAsync(entry, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to write audit event {Action} for execution {ExecutionId}", action, executionId);
        }
    }
}
