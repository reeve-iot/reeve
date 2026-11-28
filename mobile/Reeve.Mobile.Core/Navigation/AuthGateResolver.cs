namespace Reeve.Mobile.Core.Navigation;

public static class AuthGateResolver
{
    public static async Task ResolveAndReleaseAsync(
        Func<Task> applyState,
        Action releaseGate,
        Action<Exception>? onError = null)
    {
        ArgumentNullException.ThrowIfNull(applyState);
        ArgumentNullException.ThrowIfNull(releaseGate);

        try
        {
            await applyState().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            onError?.Invoke(ex);
        }
        finally
        {
            releaseGate();
        }
    }
}
