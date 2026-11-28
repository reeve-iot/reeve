using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Workloads.PluginRoll;

public interface IPluginRollLocalTurnQueue
{
    bool TryEnqueue(PluginInstallEvent turn);
}

internal sealed class PluginRollLocalTurnQueue(PluginRollTurnRunner runner, ILogger<PluginRollLocalTurnQueue> logger)
    : IPluginRollLocalTurnQueue
{
    private readonly object _gate = new();
    private readonly Dictionary<(string PluginTypeId, Guid IntentId), Task> _turns = new();

    public bool TryEnqueue(PluginInstallEvent turn)
    {
        if (turn.IntentId is not { } intentId)
        {
            logger.LogWarning(
                "Plugin roll: not queueing a turn of '{PluginTypeId}' {Version} that names no update.", turn.PluginTypeId, turn.Version);
            return false;
        }

        var key = (turn.PluginTypeId.Trim().ToLowerInvariant(), intentId);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (!_turns.TryAdd(key, done.Task))
            {
                return false;
            }
        }

        _ = Task.Run(() => RunThenForgetAsync(key, turn, done), CancellationToken.None);
        return true;
    }

    internal Task? Running(string pluginTypeId, Guid intentId)
    {
        lock (_gate)
        {
            return _turns.GetValueOrDefault((pluginTypeId.Trim().ToLowerInvariant(), intentId));
        }
    }

    private async Task RunThenForgetAsync((string, Guid) key, PluginInstallEvent turn, TaskCompletionSource done)
    {
        try
        {
            await runner.RunAsync(turn).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Plugin roll: this replica's own turn of '{PluginTypeId}' {Version} threw.", turn.PluginTypeId, turn.Version);
        }
        finally
        {
            lock (_gate)
            {
                _turns.Remove(key);
            }

            done.TrySetResult();
        }
    }
}
