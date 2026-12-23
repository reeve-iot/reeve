namespace Reeve.PluginHost.Facade;

internal static class PoolForwardedCall
{
    private static readonly AsyncLocal<bool> running = new();

    public static bool IsRunning => running.Value;

    public static async Task RunAsync(Func<Task> call)
    {
        running.Value = true;
        await call().ConfigureAwait(false);
    }
}
