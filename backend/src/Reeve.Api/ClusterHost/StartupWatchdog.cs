namespace Reeve.Api.ClusterHost;

internal sealed class StartupWatchdog(TimeProvider time) : IDisposable
{
    private readonly object gate = new();
    private ITimer? timer;
    private TimeSpan remaining;
    private long runningSince;
    private bool armed;
    private bool paused;
    private bool done;

    public void Start(TimeSpan budget, Func<Task> expired)
    {
        lock (gate)
        {
            if (armed || done)
            {
                return;
            }

            armed = true;
            remaining = budget;
            timer = time.CreateTimer(_ => Expire(expired), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            if (!paused)
            {
                Run();
            }
        }
    }

    public void Pause()
    {
        lock (gate)
        {
            if (paused)
            {
                return;
            }

            paused = true;
            if (armed && !done)
            {
                remaining -= time.GetElapsedTime(runningSince);
                timer!.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
        }
    }

    public void Resume()
    {
        lock (gate)
        {
            if (!paused)
            {
                return;
            }

            paused = false;
            if (armed && !done)
            {
                Run();
            }
        }
    }

    public void Stop()
    {
        lock (gate)
        {
            done = true;
            timer?.Dispose();
        }
    }

    public void Dispose() => Stop();

    private void Run()
    {
        runningSince = time.GetTimestamp();
        timer!.Change(remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining, Timeout.InfiniteTimeSpan);
    }

    private void Expire(Func<Task> expired)
    {
        lock (gate)
        {
            if (done || paused)
            {
                return;
            }

            done = true;
        }

        _ = RunExpiredAsync(expired);
    }

    private static async Task RunExpiredAsync(Func<Task> expired)
    {
        try
        {
            await expired();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[safe-mode] Watchdog expiry failed: {ex.GetType().Name}: {ex.Message}");
        }
    }
}

internal sealed class PauseStartupWatchdog(StartupWatchdog watchdog) : IHostedLifecycleService
{
    public Task StartingAsync(CancellationToken cancellationToken)
    {
        watchdog.Pause();
        return Task.CompletedTask;
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

internal sealed class ResumeStartupWatchdog(StartupWatchdog watchdog) : IHostedLifecycleService
{
    public Task StartingAsync(CancellationToken cancellationToken)
    {
        watchdog.Resume();
        return Task.CompletedTask;
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
