namespace Reeve.Application.Devices;

public sealed class RedescribeNotSupportedException(Guid sourceId)
    : Exception($"The plugin of source '{sourceId}' does not support re-discovery.")
{
    public Guid SourceId { get; } = sourceId;
}
