namespace Reeve.PluginHost.Instances;

internal sealed class LifecycleCall(Action<LifecycleCall> ended)
{
    public void Attach(Task plugin) =>
        plugin.ContinueWith(
            static (_, state) => ((LifecycleCall)state!).End(),
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private void End() => ended(this);
}
