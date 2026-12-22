namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed class WorkflowRunExecutionCount(IWorkflowRunMetrics metrics)
{
    private readonly Lock gate = new();
    private bool executing;
    private bool closed;

    public void Executing()
    {
        lock (gate)
        {
            if (closed || executing)
            {
                return;
            }

            executing = true;
            metrics.RunStartedExecuting();
        }
    }

    public void NotExecuting()
    {
        lock (gate)
        {
            Stop();
        }
    }

    public void Close()
    {
        lock (gate)
        {
            Stop();
            closed = true;
        }
    }

    private void Stop()
    {
        if (!executing)
        {
            return;
        }

        executing = false;
        metrics.RunStoppedExecuting();
    }
}
