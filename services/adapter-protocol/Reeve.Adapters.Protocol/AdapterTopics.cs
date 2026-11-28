namespace Reeve.Adapters.Protocol;

public static class AdapterTopics
{
    public const string Root = "reeve/adapters";

    public static string Health(string adapterType, string instanceId)
        => $"{Root}/{adapterType}/{instanceId}/health";

    public static string EventsDiscovered(string adapterType, string instanceId)
        => $"{Root}/{adapterType}/{instanceId}/events/discovered";

    public static string EventsState(string adapterType, string instanceId)
        => $"{Root}/{adapterType}/{instanceId}/events/state";

    public static string Commands(string adapterType, string instanceId, string commandKind)
        => $"{Root}/{adapterType}/{instanceId}/commands/{commandKind}";

    public static string CommandResponse(string adapterType, string instanceId, Guid correlationId)
        => $"{Root}/{adapterType}/{instanceId}/commands/responses/{correlationId}";

    public static string GattWrite(string adapterType, string instanceId)
        => $"{Root}/{adapterType}/{instanceId}/commands/gatt-write";

    public static string GattRead(string adapterType, string instanceId)
        => $"{Root}/{adapterType}/{instanceId}/commands/gatt-read";

    public static string AllHealth() => $"{Root}/+/+/health";
}
