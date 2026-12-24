namespace Reeve.PluginHost.Native;

internal sealed class CallbackGate(TaskScheduler? threads = null)
{
    private readonly Lock gate = new();
    private readonly TaskCompletionSource empty = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int running;
    private bool closed;

    public void Run(Action callback)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closed, typeof(NativePlugin));
            running++;
        }

        try
        {
            _ = PluginThread.Run(
                () =>
                {
                    try
                    {
                        callback();
                    }
                    finally
                    {
                        Leave();
                    }
                },
                threads);
        }
        catch (TaskSchedulerException)
        {
            Leave();
            throw;
        }
    }

    public Task CloseAsync()
    {
        lock (gate)
        {
            closed = true;
            if (running == 0)
            {
                empty.TrySetResult();
            }
        }

        return empty.Task;
    }

    private void Leave()
    {
        lock (gate)
        {
            running--;
            if (closed && running == 0)
            {
                empty.TrySetResult();
            }
        }
    }
}
