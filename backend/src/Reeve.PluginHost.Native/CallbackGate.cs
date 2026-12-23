namespace Reeve.PluginHost.Native;

internal sealed class CallbackGate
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

        _ = PluginThread.Run(() =>
        {
            try
            {
                callback();
            }
            finally
            {
                Leave();
            }
        });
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
