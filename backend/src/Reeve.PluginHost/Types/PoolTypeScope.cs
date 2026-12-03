using Reeve.PluginHost.Facade;

namespace Reeve.PluginHost.Types;

internal sealed class PoolTypeScope(Guid bindingId, Guid subjectId, PoolTypeContext type, PoolHostServices hostServices)
{
    private readonly object gate = new();
    private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int running;
    private bool closed;

    public Guid BindingId => bindingId;

    public Guid SubjectId => subjectId;

    public PoolTypeContext Type => type;

    public PoolHostServices HostServices => hostServices;

    internal TaskCompletionSource? Closing { get; set; }

    public bool TryBeginCall()
    {
        lock (gate)
        {
            if (closed)
            {
                return false;
            }

            running++;
            return true;
        }
    }

    public void EndCall()
    {
        lock (gate)
        {
            running--;
            if (closed && running == 0)
            {
                drained.TrySetResult();
            }
        }
    }

    public Task BeginClose()
    {
        lock (gate)
        {
            closed = true;
            if (running == 0)
            {
                drained.TrySetResult();
            }
        }

        return drained.Task;
    }
}
