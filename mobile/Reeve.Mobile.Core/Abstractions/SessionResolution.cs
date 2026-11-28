namespace Reeve.Mobile.Core.Abstractions;

public static class SessionResolution
{
    public static Task<bool> ResolveAsync(this ISessionService session, TimeSpan timeout, CancellationToken cancellationToken) =>
        session.ResolveAsync(timeout, TimeProvider.System, cancellationToken);

    public static async Task<bool> ResolveAsync(
        this ISessionService session,
        TimeSpan timeout,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (session.IsAuthenticated)
        {
            return true;
        }

        using var expiry = new CancellationTokenSource(timeout, timeProvider);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, expiry.Token);
        try
        {
            await session.InitializeAsync(wait.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"SessionResolution: the session did not resolve — {ex.GetType().Name}: {ex.Message}");
        }

        return session.IsAuthenticated;
    }
}
