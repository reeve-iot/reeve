using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Blueprints;

namespace Reeve.Infrastructure.Cluster.OwnedUnits;

public sealed class BlueprintRepositorySyncOwnedUnit(
    BlueprintRepositorySyncRunner runner,
    IOptions<BlueprintsOptions> options,
    ILogger<BlueprintRepositorySyncOwnedUnit> logger) : IOwnedUnit
{
    public const string Key = "blueprint-repository-sync";
    private readonly TimeSpan _interval = TimeSpan.FromHours(options.Value.SyncIntervalHours > 0 ? options.Value.SyncIntervalHours : 6);
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_loop is not null)
        {
            return Task.CompletedTask;
        }
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = _cts.Token;
        _loop = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(_interval);
            do
            {
                try { await runner.RunCycleAsync(token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception ex) { logger.LogError(ex, "Blueprint sync tick failed."); }
            } while (await timer.WaitForNextTickAsync(token));
        }, token);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_cts is null) return;
        await _cts.CancelAsync();
        if (_loop is not null)
        {
            try { await _loop; } catch (OperationCanceledException) { }
        }
        _cts.Dispose();
        _cts = null;
        _loop = null;
    }
}
