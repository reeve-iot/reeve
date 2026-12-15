using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Auditing;

public sealed class AuditWriter(
    ReeveDbContext dbContext,
    ISystemClock systemClock,
    ILogger<AuditWriter> logger) : IAuditWriter, IAuditWriteConfirmation
{
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(10);

    private readonly ReeveDbContext dbContext = dbContext;
    private readonly ISystemClock systemClock = systemClock;
    private readonly ILogger<AuditWriter> logger = logger;

    public async Task WriteAsync(Reeve.Application.Auditing.AuditEntry entry, CancellationToken cancellationToken = default)
    {
        _ = await TryWriteAsync(entry, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> TryWriteAsync(Reeve.Application.Auditing.AuditEntry entry, CancellationToken cancellationToken)
    {
        try
        {
            using var bounded = new CancellationTokenSource(WriteTimeout);
            await using var auditContext = AuditContext();
            if (dbContext.Database.CurrentTransaction is { } transaction)
            {
                await auditContext.Database.UseTransactionAsync(transaction.GetDbTransaction(), bounded.Token);
            }

            auditContext.AuditEntries.Add(Entity(entry, systemClock.UtcNow));
            await auditContext.SaveChangesAsync(bounded.Token);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to write audit entry for action {Action} on {EntityType}", entry.Action, entry.EntityType);
            return false;
        }
    }

    private ReeveDbContext AuditContext()
    {
        var hostOptions = (DbContextOptions<ReeveDbContext>)dbContext.GetService<IDbContextOptions>();
        var options = new DbContextOptionsBuilder<ReeveDbContext>(hostOptions)
            .UseNpgsql(dbContext.Database.GetDbConnection())
            .Options;
        return new ReeveDbContext(options);
    }

    internal static Domain.Entities.AuditEntry Entity(Reeve.Application.Auditing.AuditEntry entry, DateTimeOffset createdAtUtc) =>
        new(
            id: Guid.NewGuid(),
            userId: entry.ActorUserId,
            eventType: entry.Action,
            scope: entry.EntityType,
            description: $"{entry.Action} on {entry.EntityType}" + (entry.EntityId.HasValue ? $" ({entry.EntityId})" : ""),
            metadataJson: MetadataJson(entry.Metadata),
            createdAtUtc: createdAtUtc);

    private static string? MetadataJson(object? metadata)
    {
        if (!AutoUpdateAuditScope.IsActive)
            return metadata != null ? JsonSerializer.Serialize(metadata) : null;

        var node = metadata is null ? new JsonObject() : JsonSerializer.SerializeToNode(metadata);
        if (node is not JsonObject marked)
            return JsonSerializer.Serialize(metadata);

        marked["autoUpdate"] = true;
        return marked.ToJsonString();
    }
}
