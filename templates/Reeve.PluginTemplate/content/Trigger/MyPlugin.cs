using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Acme.MyPlugin;

public sealed class MyPlugin : ITriggerPlugin
{
    private readonly IReadOnlyDictionary<string, string> config;
    private CancellationTokenSource? cts;
    private Task? runTask;

    public MyPlugin(IReadOnlyDictionary<string, string> config)
    {
        this.config = config;
    }

    public Task StartAsync(TriggerContext context, CancellationToken cancellationToken)
    {
        cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        runTask = RunAsync(context, cts.Token);
        return Task.CompletedTask;
    }

    private async Task RunAsync(TriggerContext context, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await context.FireAsync(null, null, cancellationToken);
                await Task.Delay(TimeSpan.FromSeconds(60), cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (cts is not null)
        {
            await cts.CancelAsync();
        }
        if (runTask is not null)
        {
            try { await runTask; } catch (OperationCanceledException) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (cts is not null)
        {
            await cts.CancelAsync();
            cts.Dispose();
        }
    }
}
