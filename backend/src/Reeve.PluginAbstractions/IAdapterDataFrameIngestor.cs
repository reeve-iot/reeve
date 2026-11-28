namespace Reeve.PluginAbstractions;

/// <summary>OPTIONAL: claims session DATA frames whose <c>dataKind</c> the generic gateway doesn't
/// route. Without an implementation, such frames are silently DISCARDED. Implementations MUST be non-throwing and MUST NOT block the session read loop.</summary>
public interface IAdapterDataFrameIngestor
{
    /// <summary>Ingests a session DATA frame whose <c>dataKind</c> is private to this plugin. Both
    /// <paramref name="dataKind"/> and <paramref name="payloadJson"/> are passed verbatim.</summary>
    Task IngestAdapterDataFrameAsync(string dataKind, string payloadJson, CancellationToken cancellationToken = default);
}
