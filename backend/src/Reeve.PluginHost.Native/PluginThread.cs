namespace Reeve.PluginHost.Native;

internal static class PluginThread
{
    public static Task Run(Action callback, TaskScheduler? threads = null) =>
        Task.Factory.StartNew(callback, CancellationToken.None, TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach, threads ?? TaskScheduler.Default);

    public static void RunSurely(Action callback, TaskScheduler? threads = null)
    {
        try
        {
            _ = Run(callback, threads);
        }
        catch (TaskSchedulerException)
        {
            ThreadPool.UnsafeQueueUserWorkItem(static waiting => waiting(), callback, preferLocal: false);
        }
    }

    public static Task<T> Run<T>(Func<T> callback) =>
        Task.Factory.StartNew(callback, CancellationToken.None, TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);
}
