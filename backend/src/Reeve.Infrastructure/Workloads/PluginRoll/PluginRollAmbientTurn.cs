namespace Reeve.Infrastructure.Workloads.PluginRoll;

public static class PluginRollAmbientTurn
{
    private static readonly AsyncLocal<PluginRollTurnHandle?> CurrentHandle = new();

    public static PluginRollTurnHandle? Current => CurrentHandle.Value;

    public static PluginRollTurnHandle Begin(string pluginTypeId, Guid intentId, Guid turnId)
    {
        var handle = new PluginRollTurnHandle(pluginTypeId, intentId, turnId);
        CurrentHandle.Value = handle;
        return handle;
    }

    public static void Adopt(PluginRollTurnHandle turn) => CurrentHandle.Value = turn;
}

public sealed class PluginRollTurnHandle(string pluginTypeId, Guid intentId, Guid turnId) : IDisposable
{
    private volatile bool _finished;

    public string PluginTypeId { get; } = pluginTypeId;

    public Guid IntentId { get; } = intentId;

    public Guid TurnId { get; } = turnId;

    public bool Finished => _finished;

    public void Dispose() => _finished = true;
}
