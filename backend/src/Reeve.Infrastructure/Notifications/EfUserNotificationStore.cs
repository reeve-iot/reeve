using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Notifications;
using Reeve.Contracts;
using Reeve.Contracts.Automations;
using Reeve.Domain.Alerts;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Alerts.Delivery;
using Reeve.Infrastructure.Persistence;
using Reeve.Domain;

namespace Reeve.Infrastructure.Notifications;

public sealed class EfUserNotificationStore(IServiceScopeFactory scopes, INotificationSinkCatalog sinks) : IUserNotificationStore
{
    internal const int LevelLimit = 16;

    public async Task<long> AddAsync(Guid userId, string title, string message, string level, CameraNotificationMedia? cameraMedia,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(level);
        var known = (await sinks.ListAsync(cancellationToken).ConfigureAwait(false)).Select(sink => sink.InstanceId).ToArray();
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var notification = new UserNotificationRow
        {
            UserId = userId,
            Title = BoundedText.Cap(title, AlertDeliveryText.TitleLimit),
            Message = BoundedText.Cap(message, AlertDeliveryText.MessageLimit),
            Level = BoundedText.Cap(level, LevelLimit),
            CameraMediaJson = cameraMedia is null ? null : JsonSerializer.Serialize(cameraMedia, JsonSerializerOptions.Web),
        };
        db.UserNotifications.Add(notification);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        foreach (var sinkId in await AlertDeliverySinks.LockExistingAsync(db, known, cancellationToken).ConfigureAwait(false))
        {
            db.AlertDeliveryOutbox.Add(new AlertDeliveryOutboxRow
            {
                UserNotificationId = notification.Id,
                SinkInstanceId = sinkId,
                Title = notification.Title,
                Message = notification.Message,
                Level = notification.Level,
                State = "Pending",
            });
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return notification.Id;
    }

    public async Task<IReadOnlyList<UserNotificationResponse>> ReadAsync(Guid userId, long afterId, int limit,
        CancellationToken cancellationToken = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var rows = await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().UserNotifications.AsNoTracking()
            .Where(row => row.UserId == userId && row.Id > afterId)
            .OrderByDescending(row => row.Id).Take(limit)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        rows.Reverse();
        return [.. rows.Select(row => new UserNotificationResponse(row.Id, row.Title, row.Message, row.Level, row.CreatedAtUtc)
        {
            CameraMedia = row.CameraMediaJson is null
                ? null
                : JsonSerializer.Deserialize<CameraNotificationMedia>(row.CameraMediaJson, JsonSerializerOptions.Web),
        })];
    }

    public async Task<long> LatestIdAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().UserNotifications.AsNoTracking()
            .Where(row => row.UserId == userId)
            .MaxAsync(row => (long?)row.Id, cancellationToken).ConfigureAwait(false) ?? 0;
    }
}
