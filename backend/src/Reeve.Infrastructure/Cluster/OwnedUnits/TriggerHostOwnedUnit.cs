using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Automations;

namespace Reeve.Infrastructure.Cluster.OwnedUnits;

public sealed class TriggerHostOwnedUnit(TriggerSyncRunner runner) : IOwnedUnit
{
    public const string Key = "trigger-host";
    private readonly TimeSpan _interval = TimeSpan.FromSeconds(30);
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
        _loop = Task.Run(() => runner.RunSyncLoopAsync(includeLeaderOwned: true, _interval, token), token);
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
        await runner.StopLeaderOwnedTriggersAsync();
    }
}
