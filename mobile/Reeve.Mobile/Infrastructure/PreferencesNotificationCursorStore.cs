using System.Text.Json;
using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Infrastructure;

public sealed class PreferencesNotificationCursorStore : INotificationCursorStore
{
    private const string CursorKey = "reeve.notifications.cursor";

    public NotificationCursor? Load()
    {
        var raw = Preferences.Default.Get(CursorKey, string.Empty);
        if (string.IsNullOrEmpty(raw))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<NotificationCursor>(raw);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public void Save(NotificationCursor cursor) => Preferences.Default.Set(CursorKey, JsonSerializer.Serialize(cursor));

    public void Clear() => Preferences.Default.Remove(CursorKey);
}
