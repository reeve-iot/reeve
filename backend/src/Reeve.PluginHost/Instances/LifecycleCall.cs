namespace Reeve.PluginHost.Instances;

internal enum LifecycleKind
{
    Start,
    Stop,
    Dispose,
}

internal sealed class LifecycleCall(LifecycleKind kind, Action<LifecycleCall> ended)
{
    private readonly TaskCompletionSource endedSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public LifecycleKind Kind => kind;

    public Task Ended => endedSignal.Task;

    public void Attach(Task plugin) =>
        PluginCalls.Observed(plugin).ContinueWith(
            static (_, state) => ((LifecycleCall)state!).End(),
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private void End()
    {
        ended(this);
        endedSignal.TrySetResult();
    }
}
