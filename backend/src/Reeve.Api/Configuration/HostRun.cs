namespace Reeve.Api.Configuration;

internal static class HostRun
{
    public static async Task<Exception?> RunAsync(IHost host)
    {
        var applicationStarted = host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStarted;
        try
        {
            try
            {
                await host.StartAsync();
                await host.WaitForShutdownAsync();
            }
            finally
            {
                if (host is IAsyncDisposable asyncDisposable)
                {
                    await asyncDisposable.DisposeAsync();
                }
                else
                {
                    host.Dispose();
                }
            }
        }
        catch (Exception ex) when (applicationStarted.IsCancellationRequested)
        {
            return ex;
        }

        return null;
    }
}
