namespace Reeve.Mobile.Core.Abstractions;

public sealed record NotificationCursor(Guid UserId, long? ReadTo, IReadOnlyList<long> ShownIds);

public interface INotificationCursorStore
{
    NotificationCursor? Load();

    void Save(NotificationCursor cursor);

    void Clear();
}
