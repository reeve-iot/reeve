namespace Reeve.PluginHost.Native;

internal static class PluginThread
{
    public static Task Run(Action callback) =>
        Task.Factory.StartNew(callback, CancellationToken.None, TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);

    public static Task<T> Run<T>(Func<T> callback) =>
        Task.Factory.StartNew(callback, CancellationToken.None, TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);
}
