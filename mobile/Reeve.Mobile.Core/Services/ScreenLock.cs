using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.Services;

public enum ScreenLockState
{
    Locked,

    Unlocked,

    Closed,
}

public enum BiometricLockChoice
{
    Unlock,

    SignOut,
}

public interface IScreenLockSurface
{
    Task ShowCoverAsync();

    Task RemoveCoverAsync();

    Task<BiometricAuthenticationOutcome> PromptInForegroundAsync();

    Task<BiometricLockChoice> AskAsync();

    void MoveToBackground();
}

public sealed class ScreenLock
{
    private static readonly Task<bool> Delivered = Task.FromResult(true);
    private static readonly Task<bool> Dropped = Task.FromResult(false);

    private readonly IScreenLockSurface surface;
    private readonly ISessionService session;
    private readonly ISettingsService settings;
    private readonly IBiometricAuthenticator authenticator;
    private readonly object gate = new();

    private ScreenLockState state = ScreenLockState.Locked;
    private TaskCompletionSource<bool> waiters = NewWaiters();
    private int generation;
    private bool startRan;

    public ScreenLock(
        IScreenLockSurface surface,
        ISessionService session,
        ISettingsService settings,
        IBiometricAuthenticator authenticator)
    {
        ArgumentNullException.ThrowIfNull(surface);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(authenticator);
        this.surface = surface;
        this.session = session;
        this.settings = settings;
        this.authenticator = authenticator;
    }

    public ScreenLockState State
    {
        get
        {
            lock (gate)
            {
                return state;
            }
        }
    }

    public Task<bool> WhenUnlockedAsync()
    {
        lock (gate)
        {
            return state switch
            {
                ScreenLockState.Unlocked => Delivered,
                ScreenLockState.Closed => Dropped,
                _ => waiters.Task,
            };
        }
    }

    public Task UnlockOnStartAsync()
    {
        int run;
        lock (gate)
        {
            if (startRan || state != ScreenLockState.Locked)
            {
                return Task.CompletedTask;
            }

            startRan = true;
            run = generation;
        }

        return RunAsync(run);
    }

    public Task RelockAsync()
    {
        int run;
        lock (gate)
        {
            if (state != ScreenLockState.Unlocked || !session.IsAuthenticated)
            {
                return Task.CompletedTask;
            }

            state = ScreenLockState.Locked;
            waiters = NewWaiters();
            run = ++generation;
        }

        return RunAsync(run);
    }

    public void SessionEnded() => Settle(run: null, ScreenLockState.Unlocked);

    public void Close() => Settle(run: null, ScreenLockState.Closed);

    private async Task RunAsync(int run)
    {
        var coverShown = false;
        try
        {
            if (session.IsAuthenticated
                && await settings.GetBiometricUnlockEnabledAsync()
                && await authenticator.IsAvailableAsync())
            {
                await surface.ShowCoverAsync();
                coverShown = true;
                await AnswerAsync(run);
            }
        }
        finally
        {
            if (IsCurrent(run))
            {
                if (coverShown)
                {
                    await surface.RemoveCoverAsync();
                }

                Settle(run, ScreenLockState.Unlocked);
            }
        }
    }

    private async Task AnswerAsync(int run)
    {
        while (IsCurrent(run))
        {
            var step = BiometricUnlockPolicy.StepFor(await surface.PromptInForegroundAsync());
            if (!IsCurrent(run) || step == BiometricUnlockStep.Enter)
            {
                return;
            }

            if (step == BiometricUnlockStep.SignOut)
            {
                await session.LogoutAsync();
                return;
            }

            if (step == BiometricUnlockStep.Background)
            {
                surface.MoveToBackground();
            }

            var choice = await surface.AskAsync();
            if (!IsCurrent(run))
            {
                return;
            }

            if (choice == BiometricLockChoice.SignOut)
            {
                await session.LogoutAsync();
                return;
            }
        }
    }

    private bool IsCurrent(int run)
    {
        lock (gate)
        {
            return state == ScreenLockState.Locked && generation == run;
        }
    }

    private void Settle(int? run, ScreenLockState settled)
    {
        TaskCompletionSource<bool> released;
        lock (gate)
        {
            if (state != ScreenLockState.Locked || (run is { } expected && expected != generation))
            {
                if (settled == ScreenLockState.Closed && state != ScreenLockState.Closed)
                {
                    state = ScreenLockState.Closed;
                }

                return;
            }

            state = settled;
            released = waiters;
        }

        released.TrySetResult(settled == ScreenLockState.Unlocked);
    }

    private static TaskCompletionSource<bool> NewWaiters() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}
