namespace Reeve.Mobile.Tests;

internal sealed class UiContext : SynchronizationContext
{
    public override void Post(SendOrPostCallback d, object? state) =>
        ThreadPool.QueueUserWorkItem(_ => Run(() => d(state)));

    public void Run(Action action)
    {
        var previous = Current;
        SetSynchronizationContext(this);
        try
        {
            action();
        }
        finally
        {
            SetSynchronizationContext(previous);
        }
    }

    public Task RunAsync(Func<Task> action)
    {
        Task? task = null;
        Run(() => task = action());
        return task!;
    }
}
