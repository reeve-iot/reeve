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
    private int succeeded;

    public LifecycleKind Kind => kind;

    public Task Ended => endedSignal.Task;

    public bool Succeeded => Volatile.Read(ref succeeded) == 1;

    public void Attach(Task plugin) =>
        plugin.ContinueWith(
            static (task, state) => ((LifecycleCall)state!).End(task.IsCompletedSuccessfully),
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private void End(bool completedSuccessfully)
    {
        Volatile.Write(ref succeeded, completedSuccessfully ? 1 : 0);
        ended(this);
        endedSignal.TrySetResult();
    }
}
