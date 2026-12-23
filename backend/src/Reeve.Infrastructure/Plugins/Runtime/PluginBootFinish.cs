using Microsoft.Extensions.Hosting;

namespace Reeve.Infrastructure.Plugins.Runtime;

public sealed class PluginBootFinish(PluginRuntimeRecords records, PluginStartupState startup) : IHostedService
{
    private readonly CancellationTokenSource _stopping = new();
    private Task _finish = Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _finish = Task.Run(() => FinishWhenSettledAsync(_stopping.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        await _finish.ConfigureAwait(false);
    }

    private async Task FinishWhenSettledAsync(CancellationToken stopping)
    {
        try
        {
            await startup.WaitSettledAsync(stopping).ConfigureAwait(false);
            records.MarkBootFinished();
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
    }
}
