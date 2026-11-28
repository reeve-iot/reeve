namespace Reeve.PluginAbstractions;

public interface IPluginAuditSink
{
    /// <summary>Writes an audit entry. <paramref name="metadata"/> is serialised to JSON and must be JSON-shaped: a string, a
    /// boolean, a number, null, a JsonElement, or a dictionary, list or plain object of those.</summary>
    Task WriteAsync(
        string action,
        string entityType,
        Guid? entityId = null,
        Guid? actorUserId = null,
        object? metadata = null,
        CancellationToken cancellationToken = default);
}
