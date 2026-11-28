namespace Reeve.Mobile.Core.Navigation;

public static class AuthGatedNavigation
{
    public static async Task NavigateAsync(
        IAuthGate? gate,
        Func<Task> pushAsync,
        Func<Task> redirectToLoginAsync)
    {
        ArgumentNullException.ThrowIfNull(pushAsync);
        ArgumentNullException.ThrowIfNull(redirectToLoginAsync);

        if (gate is null)
        {
            await redirectToLoginAsync().ConfigureAwait(false);
            return;
        }

        if (!await gate.AwaitAuthResolvedAsync().ConfigureAwait(false))
        {
            return;
        }

        if (gate.IsAuthenticated)
        {
            await pushAsync().ConfigureAwait(false);
        }
        else
        {
            await redirectToLoginAsync().ConfigureAwait(false);
        }
    }
}
