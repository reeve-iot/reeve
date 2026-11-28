using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.Services;

public sealed class ExternalSignInWatchdog : IOidcAuthenticator, IExternalSignInWatchdog
{
    public static readonly TimeSpan DefaultCallbackGrace = TimeSpan.FromSeconds(2);

    public const string AbandonedMessage =
        "The external sign-in was abandoned: the app was resumed without a callback.";

    private readonly IOidcAuthenticator inner;
    private readonly Func<TimeSpan, CancellationToken, Task> delayAsync;
    private readonly TimeSpan callbackGrace;
    private readonly object gate = new();

    private Attempt? outstanding;

    public ExternalSignInWatchdog(
        IOidcAuthenticator inner,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        TimeSpan? callbackGrace = null)
    {
        this.inner = inner;
        this.delayAsync = delayAsync ?? Task.Delay;
        this.callbackGrace = callbackGrace ?? DefaultCallbackGrace;
    }

    public async Task<Uri> AuthenticateAsync(Uri startUri, Uri callbackUri, CancellationToken cancellationToken = default)
    {
        var attempt = new Attempt(cancellationToken);
        lock (gate)
        {
            outstanding = attempt;
        }

        try
        {
            var pending = inner.AuthenticateAsync(startUri, callbackUri, attempt.Cancellation.Token);

            var finished = await Task.WhenAny(pending, attempt.Abandoned.Task).ConfigureAwait(false);
            if (ReferenceEquals(finished, pending))
            {
                return await pending.ConfigureAwait(false);
            }

            Abandon(attempt, pending);
            throw new OperationCanceledException(AbandonedMessage);
        }
        finally
        {
            lock (gate)
            {
                if (ReferenceEquals(outstanding, attempt))
                {
                    outstanding = null;
                }
            }
        }
    }

    public void OnAppResumed()
    {
        Attempt? attempt;
        lock (gate)
        {
            attempt = outstanding;
        }

        if (attempt is null || !attempt.TryArm())
        {
            return;
        }

        _ = ArmAsync(attempt);
    }

    private async Task ArmAsync(Attempt attempt)
    {
        try
        {
            await delayAsync(callbackGrace, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        lock (gate)
        {
            if (!ReferenceEquals(outstanding, attempt))
            {
                return;
            }
        }

        attempt.Abandoned.TrySetResult(true);
    }

    private static void Abandon(Attempt attempt, Task<Uri> pending)
    {
        try
        {
            attempt.Cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        _ = pending.ContinueWith(
            static (task, state) =>
            {
                _ = task.Exception;
                ((Attempt)state!).Cancellation.Dispose();
            },
            attempt,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private sealed class Attempt
    {
        public Attempt(CancellationToken callerToken) =>
            Cancellation = CancellationTokenSource.CreateLinkedTokenSource(callerToken);

        public CancellationTokenSource Cancellation { get; }

        public TaskCompletionSource<bool> Abandoned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private int armed;

        public bool TryArm() => Interlocked.Exchange(ref armed, 1) == 0;
    }
}
