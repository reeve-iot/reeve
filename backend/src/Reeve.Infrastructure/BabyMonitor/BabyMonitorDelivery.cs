using Microsoft.Extensions.Logging;
using Reeve.Application.BabyMonitor;
using Reeve.Contracts;

namespace Reeve.Infrastructure.BabyMonitor;

internal interface IBabyMonitorRoomStore
{
    Task SaveAsync(BabyMonitorSavedRoom room);

    Task ClearAsync();
}

internal sealed class BabyMonitorDelivery(
    Guid profileId, IBabyMonitorMessageSender sender, IBabyMonitorRoomStore store, TimeProvider time, ILogger logger)
{
    public static readonly TimeSpan SendLimit = TimeSpan.FromSeconds(2);

    private Task sent = Task.CompletedTask;
    private Task saved = Task.CompletedTask;
    private object? newest;

    public Task Settled => Task.WhenAll(sent, saved);

    public void Send(IReadOnlyCollection<Guid> userIds, BabyMonitorMessage message) => sent = SendAfterAsync(sent, userIds, message);

    public void Save(BabyMonitorSavedRoom room)
    {
        newest = room;
        saved = WriteAfterAsync(Task.WhenAll(sent, saved), room, () => store.SaveAsync(room));
    }

    public void Clear()
    {
        var cleared = newest = new object();
        saved = WriteAfterAsync(Task.WhenAll(sent, saved), cleared, store.ClearAsync);
    }

    private async Task SendAfterAsync(Task previous, IReadOnlyCollection<Guid> userIds, BabyMonitorMessage message)
    {
        await previous;
        await Task.WhenAll(userIds.Select(userId => SendOneAsync(userId, message)));
    }

    private async Task SendOneAsync(Guid userId, BabyMonitorMessage message)
    {
        using var limit = new CancellationTokenSource(SendLimit, time);
        try
        {
            await sender.SendAsync(userId, message, limit.Token).WaitAsync(limit.Token);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception,
                "Baby monitor profile {ProfileId}: the {Kind} message did not reach user {UserId}; the phone learns it from its next heartbeat.",
                profileId, message.Kind, userId);
        }
    }

    private async Task WriteAfterAsync(Task previous, object written, Func<Task> write)
    {
        await previous;
        if (!ReferenceEquals(written, newest))
        {
            return;
        }

        try
        {
            await write();
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception,
                "Baby monitor profile {ProfileId}: the alarm state could not be stored; it is kept in memory and would be lost if this replica stops now.",
                profileId);
        }
    }
}
