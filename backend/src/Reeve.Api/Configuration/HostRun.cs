namespace Reeve.Api.Configuration;

internal static class HostRun
{
    public static async Task RunAsync(IHost host, TextWriter error)
    {
        var stopRequested = false;
        await using var owned = (IAsyncDisposable)host;
        host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping
            .Register(() => stopRequested = !HasFaultedService(host.Services));
        try
        {
            await host.StartAsync();
            await host.WaitForShutdownAsync();
        }
        catch (Exception exception) when (stopRequested)
        {
            await error.WriteLineAsync($"[stop] {exception.GetType().Name}: {exception.Message.ReplaceLineEndings(" ")}");
        }
    }

    private static bool HasFaultedService(IServiceProvider services) =>
        services.GetServices<IHostedService>().OfType<BackgroundService>().Any(service => service.ExecuteTask is { IsFaulted: true });
}
