namespace Reeve.Mobile.Core.Services;

public static class WriteOutcomeHandler
{
    public const string RefusedNotice = "The change was not saved. Refreshing.";
    public const string UnconfirmedNotice = "Saved, but not every server has confirmed it yet. Refreshing.";

    public static bool IsOutcome(Exception exception) => exception is WriteRefusedException or WriteUnconfirmedException;

    public static bool TryGetNotice(Exception exception, out string notice)
    {
        notice = exception switch
        {
            WriteRefusedException => RefusedNotice,
            WriteUnconfirmedException => UnconfirmedNotice,
            _ => string.Empty,
        };
        return notice.Length > 0;
    }

    public static bool TryGetNotice(Exception exception, string refusedNotice, string unconfirmedNotice, out string notice)
    {
        notice = exception switch
        {
            WriteRefusedException => refusedNotice,
            WriteUnconfirmedException => unconfirmedNotice,
            _ => string.Empty,
        };
        return notice.Length > 0;
    }

    public static async Task<bool> TryHandleAsync(Exception exception, Action<string> showNotice, Func<Task> refresh)
    {
        if (!TryGetNotice(exception, out var notice)) return false;
        showNotice(notice);
        try { await refresh().ConfigureAwait(false); }
        catch { }
        return true;
    }

    public static async Task<bool> TryHandleAsync(Exception exception, string refusedNotice, string unconfirmedNotice,
        Action<string> showNotice, Func<Task> refresh)
    {
        if (!TryGetNotice(exception, refusedNotice, unconfirmedNotice, out var notice)) return false;
        showNotice(notice);
        try { await refresh().ConfigureAwait(false); }
        catch { }
        return true;
    }
}
