using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Instances;

internal static class PluginCalls
{
    public static Task Start(Func<CancellationToken, Task> call, CancellationToken cancellationToken) =>
        Task.Run(() => call(cancellationToken), CancellationToken.None);

    public static Task<T> Start<T>(Func<CancellationToken, Task<T>> call, CancellationToken cancellationToken) =>
        Task.Run(() => call(cancellationToken), CancellationToken.None);

    public static async Task RunAsync(Func<CancellationToken, Task> call, CancellationToken cancellationToken, LifecycleCall? tracked = null)
    {
        var task = Start(call, cancellationToken);
        tracked?.Attach(task);
        try
        {
            await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            throw Failed(exception, cancellationToken);
        }
    }

    public static async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> call, CancellationToken cancellationToken, LifecycleCall? tracked = null)
    {
        var task = Start(call, cancellationToken);
        tracked?.Attach(task);
        try
        {
            return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            throw Failed(exception, cancellationToken);
        }
    }

    private static Exception Failed(Exception exception, CancellationToken cancellationToken)
    {
        return exception is OperationCanceledException && cancellationToken.IsCancellationRequested
            ? exception
            : PluginFailures.ToCallException(exception);
    }
}
