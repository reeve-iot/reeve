namespace Reeve.Mobile.Core.Android;

public sealed class PushRefreshCoalescer
{
    private const int Idle = 0;

    private const int Running = 1;

    private const int RunningDirty = 2;

    private const long NeverRendered = long.MinValue;

    private readonly Func<Task> render;
    private readonly Action<string> log;
    private readonly TimeSpan minimumRenderInterval;
    private readonly TimeProvider timeProvider;

    private int state = Idle;

    private long lastRenderFinishedAt = NeverRendered;

    public PushRefreshCoalescer(
        Func<Task> render,
        Action<string>? log = null,
        TimeSpan? minimumRenderInterval = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(render);
        this.render = render;
        this.log = log ?? (message => System.Diagnostics.Debug.WriteLine(message));
        var floor = minimumRenderInterval ?? WidgetRefresh.MinimumPushRenderInterval;
        this.minimumRenderInterval = floor > TimeSpan.Zero ? floor : TimeSpan.Zero;
        this.timeProvider = timeProvider ?? TimeProvider.System;
    }

    public Task Request()
    {
        while (true)
        {
            var observed = Volatile.Read(ref state);

            if (observed == Idle)
            {
                if (Interlocked.CompareExchange(ref state, Running, Idle) == Idle)
                {
                    return Task.Run(DrainAsync);
                }

                continue;
            }

            if (Interlocked.CompareExchange(ref state, RunningDirty, observed) == observed)
            {
                return Task.CompletedTask;
            }
        }
    }

    private async Task DrainAsync()
    {
        while (true)
        {
            await WaitOutTheFloorAsync().ConfigureAwait(false);

            Interlocked.CompareExchange(ref state, Running, RunningDirty);

            try
            {
                await render().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                log($"PushRefreshCoalescer: a push-driven refresh failed — {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref lastRenderFinishedAt, timeProvider.GetTimestamp());
            }

            if (Interlocked.CompareExchange(ref state, Idle, Running) == Running)
            {
                return;
            }
        }
    }

    private async Task WaitOutTheFloorAsync()
    {
        if (minimumRenderInterval <= TimeSpan.Zero)
        {
            return;
        }

        var previous = Interlocked.Read(ref lastRenderFinishedAt);
        if (previous == NeverRendered)
        {
            return;
        }

        var remaining = minimumRenderInterval - timeProvider.GetElapsedTime(previous);
        if (remaining <= TimeSpan.Zero)
        {
            return;
        }

        await Task.Delay(remaining > minimumRenderInterval ? minimumRenderInterval : remaining, timeProvider)
            .ConfigureAwait(false);
    }
}
