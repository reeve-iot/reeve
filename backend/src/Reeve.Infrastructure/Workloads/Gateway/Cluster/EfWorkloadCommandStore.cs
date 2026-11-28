using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Workloads.Gateway.Cluster;

public sealed class EfWorkloadCommandStore(
    ReeveDbContext db, IDataProtectionProvider dataProtection, ILogger<EfWorkloadCommandStore> logger) : IWorkloadCommandStore
{
    private readonly WorkloadCommandPayloadProtector protector = new(dataProtection);

    public async Task CreateAsync(WorkloadCommand command, CancellationToken cancellationToken = default)
    {
        var persisted = command.WithPayloads(protector.Protect(command.PayloadJson), protector.Protect(command.ResponseJson));
        db.WorkloadCommands.Add(persisted);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        db.Entry(persisted).State = EntityState.Detached;
        if (persisted.DeliverByUtc is { } deliverBy)
        {
            var window = deliverBy - persisted.CreatedAtUtc;
            await db.WorkloadCommands
                .Where(c => c.Id == persisted.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.DeliverByUtc, c => (DateTimeOffset?)(DateTimeOffset.UtcNow + window)),
                    cancellationToken)
                .ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<WorkloadCommand?> GetAsync(Guid commandId, CancellationToken cancellationToken = default)
    {
        var row = await db.WorkloadCommands.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == commandId, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        if (protector.TryUnprotect(row.ResponseJson, out var response))
        {
            return row.WithPayloads(null, response);
        }

        logger.LogError("The response of workload command {CommandId} cannot be decrypted; it is reported as failed.", row.Id);
        return row.WithUnreadableContent("The command response could not be read.", row.RespondedAtUtc ?? row.CreatedAtUtc);
    }

    public async Task<WorkloadCommand?> GetByCorrelationAsync(Guid instanceId, Guid correlationId, CancellationToken cancellationToken = default)
    {
        var row = await db.WorkloadCommands.AsNoTracking()
            .FirstOrDefaultAsync(c => c.InstanceId == instanceId && c.CorrelationId == correlationId, cancellationToken)
            .ConfigureAwait(false);
        return row?.WithPayloads(null, null);
    }

    public async Task<PendingWorkloadCommands> GetPendingForInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default)
    {
        var rows = await db.WorkloadCommands.AsNoTracking()
            .Where(c => c.InstanceId == instanceId && c.State == WorkloadCommandState.Pending)
            .OrderBy(c => c.CreatedAtUtc)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var deliverable = new List<WorkloadCommand>(rows.Count);
        var unreadable = new List<WorkloadCommand>();
        foreach (var row in rows)
        {
            if (protector.TryUnprotect(row.PayloadJson, out var payload))
            {
                deliverable.Add(row.WithPayloads(payload, null));
            }
            else
            {
                logger.LogError("The payload of workload command {CommandId} for instance {InstanceId} cannot be decrypted; the command is failed.", row.Id, row.InstanceId);
                unreadable.Add(row.WithPayloads(null, null));
            }
        }

        return new PendingWorkloadCommands(deliverable, unreadable);
    }

    public async Task<int> ExpireOverdueAsync(Guid instanceId, CancellationToken cancellationToken = default)
    {
        return await db.WorkloadCommands
            .Where(c => c.InstanceId == instanceId && c.State == WorkloadCommandState.Pending
                        && c.DeliverByUtc != null && c.DeliverByUtc <= DateTimeOffset.UtcNow)
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.State, WorkloadCommandState.TimedOut)
                .SetProperty(c => c.Error, "Not delivered before the caller's deadline.")
                .SetProperty(c => c.PayloadJson, (string?)null)
                .SetProperty(c => c.RespondedAtUtc, c => DateTimeOffset.UtcNow)
                .SetProperty(c => c.Version, c => c.Version + 1), cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<bool> TryClaimForDeliveryAsync(Guid commandId, CancellationToken cancellationToken = default)
    {
        var affected = await db.WorkloadCommands
            .Where(c => c.Id == commandId && c.State == WorkloadCommandState.Pending
                        && (c.DeliverByUtc == null || c.DeliverByUtc > DateTimeOffset.UtcNow))
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.State, WorkloadCommandState.Delivered)
                .SetProperty(c => c.PayloadJson, (string?)null)
                .SetProperty(c => c.Version, c => c.Version + 1), cancellationToken)
            .ConfigureAwait(false);
        return affected == 1;
    }

    public async Task<bool> MarkSentAsync(Guid commandId, Guid sessionId, CancellationToken cancellationToken = default)
    {
        var affected = await db.WorkloadCommands
            .Where(c => c.Id == commandId && c.SentToSessionId == null)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.SentToSessionId, (Guid?)sessionId), cancellationToken)
            .ConfigureAwait(false);
        return affected == 1;
    }

    public async Task<bool> TryMarkDeliveryFailedAsync(Guid commandId, string error, DateTimeOffset nowUtc, CancellationToken cancellationToken = default)
    {
        var truncated = error is { Length: > WorkloadCommand.MaxErrorLength }
            ? error[..WorkloadCommand.MaxErrorLength]
            : error;
        var affected = await db.WorkloadCommands
            .Where(c => c.Id == commandId && c.State == WorkloadCommandState.Delivered)
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.State, WorkloadCommandState.Failed)
                .SetProperty(c => c.Error, truncated)
                .SetProperty(c => c.PayloadJson, (string?)null)
                .SetProperty(c => c.RespondedAtUtc, nowUtc)
                .SetProperty(c => c.Version, c => c.Version + 1), cancellationToken)
            .ConfigureAwait(false);
        return affected == 1;
    }

    public async Task<int> FailSentToSessionAsync(Guid instanceId, Guid sessionId, string error, string errorCode,
        DateTimeOffset nowUtc, CancellationToken cancellationToken = default)
    {
        return await db.WorkloadCommands
            .Where(c => c.InstanceId == instanceId && c.State == WorkloadCommandState.Delivered && c.SentToSessionId == sessionId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.State, WorkloadCommandState.Failed)
                .SetProperty(c => c.Error, error)
                .SetProperty(c => c.ErrorCode, errorCode)
                .SetProperty(c => c.RespondedAtUtc, nowUtc)
                .SetProperty(c => c.Version, c => c.Version + 1), cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<bool> UpdateAsync(WorkloadCommand command, CancellationToken cancellationToken = default)
    {
        if (!command.IsCompleted)
        {
            throw new ArgumentException("Only a terminal transition is persisted.", nameof(command));
        }

        var response = protector.Protect(command.ResponseJson);
        var affected = await db.WorkloadCommands
            .Where(c => c.Id == command.Id
                        && (c.State == WorkloadCommandState.Pending || c.State == WorkloadCommandState.Delivered))
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.State, command.State)
                .SetProperty(c => c.Error, command.Error)
                .SetProperty(c => c.ErrorCode, command.ErrorCode)
                .SetProperty(c => c.RespondedAtUtc, command.RespondedAtUtc)
                .SetProperty(c => c.PayloadJson, (string?)null)
                .SetProperty(c => c.ResponseJson, response)
                .SetProperty(c => c.Version, c => c.Version + 1), cancellationToken)
            .ConfigureAwait(false);
        return affected == 1;
    }

    public async Task ScrubAsync(Guid commandId, CancellationToken cancellationToken = default)
    {
        await db.WorkloadCommands
            .Where(c => c.Id == commandId
                        && (c.State == WorkloadCommandState.Succeeded
                            || c.State == WorkloadCommandState.Failed
                            || c.State == WorkloadCommandState.TimedOut))
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.PayloadJson, (string?)null)
                .SetProperty(c => c.ResponseJson, (string?)null), cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<int> DeleteStaleAsync(DateTimeOffset cutoffUtc, CancellationToken cancellationToken = default)
    {
        return await db.WorkloadCommands
            .Where(c => (c.RespondedAtUtc != null && c.RespondedAtUtc < cutoffUtc)
                        || (c.RespondedAtUtc == null && c.CreatedAtUtc < cutoffUtc))
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);
    }
}
