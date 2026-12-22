namespace Reeve.Infrastructure.BabyMonitor;

internal sealed class BabyMonitorBackgroundRead<T>(TimeProvider time, TimeSpan every)
{
    private Task<T>? running;
    private long? startedAt;

    public Task Settled => running?.ContinueWith(static _ => { }, TaskScheduler.Default) ?? Task.CompletedTask;

    public void StartWhenDue(Func<Task<T>> read)
    {
        if (running is not null || (startedAt is { } last && time.GetElapsedTime(last) < every))
        {
            return;
        }

        startedAt = time.GetTimestamp();
        running = Task.Run(read);
    }

    public Task<T>? TakeFinished()
    {
        if (running is not { IsCompleted: true } finished)
        {
            return null;
        }

        running = null;
        return finished;
    }

    public void MakeDue() => startedAt = null;
}
