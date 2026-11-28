namespace Reeve.Mobile.Core.Navigation;

public enum IntentDelivery
{
    Fresh,

    RestoredActivity,

    LaunchedFromHistory
}

public sealed class ExternalOpenRequests
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(15);

    public static readonly TimeSpan HostWaitLimit = TimeSpan.FromMinutes(3);

    private readonly TimeProvider clock;
    private readonly object sync = new();
    private OpenRequestTicket? pending;

    public ExternalOpenRequests(TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        this.clock = clock;
    }

    public static IntentDelivery Classify(bool activityRestored, bool launchedFromHistory) =>
        activityRestored
            ? IntentDelivery.RestoredActivity
            : launchedFromHistory ? IntentDelivery.LaunchedFromHistory : IntentDelivery.Fresh;

    public OpenRequestTicket? Admit(IntentDelivery delivery, bool carriesRequest)
    {
        lock (sync)
        {
            pending = carriesRequest && delivery == IntentDelivery.Fresh
                ? new OpenRequestTicket(this, clock.GetTimestamp())
                : null;
            return pending;
        }
    }

    internal void Restart(OpenRequestTicket ticket)
    {
        lock (sync)
        {
            if (ReferenceEquals(pending, ticket))
            {
                ticket.StartedAt = clock.GetTimestamp();
            }
        }
    }

    internal bool TryConsume(OpenRequestTicket ticket, bool hostOnScreen)
    {
        lock (sync)
        {
            if (!ReferenceEquals(pending, ticket))
            {
                return false;
            }

            pending = null;
            return hostOnScreen && clock.GetElapsedTime(ticket.StartedAt) <= MaxAge;
        }
    }

    internal async Task<bool> WaitForHostAsync(
        OpenRequestTicket ticket,
        Task hostAndSignInResolved,
        Func<CancellationToken, Task> hostActivated)
    {
        try
        {
            await hostAndSignInResolved.WaitAsync(HostWaitLimit, clock).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return false;
        }

        Restart(ticket);
        using var activationWindow = new CancellationTokenSource(MaxAge, clock);
        try
        {
            await hostActivated(activationWindow.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}

public sealed class OpenRequestTicket
{
    private readonly ExternalOpenRequests owner;

    internal OpenRequestTicket(ExternalOpenRequests owner, long startedAt)
    {
        this.owner = owner;
        StartedAt = startedAt;
    }

    internal long StartedAt { get; set; }

    public bool TryConsume(bool hostOnScreen) => owner.TryConsume(this, hostOnScreen);

    public Task<bool> WaitForHostAsync(Task hostAndSignInResolved, Func<CancellationToken, Task> hostActivated)
    {
        ArgumentNullException.ThrowIfNull(hostAndSignInResolved);
        ArgumentNullException.ThrowIfNull(hostActivated);
        return owner.WaitForHostAsync(this, hostAndSignInResolved, hostActivated);
    }
}
