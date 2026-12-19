namespace Reeve.PluginHost.Envelope;

internal interface IScopeHost
{
    Task<ReadOnlyMemory<byte>> OpenAsync(ReadOnlyMemory<byte> opening, bool describe, CancellationToken cancellationToken);

    Task CloseAsync(Guid bindingId, CancellationToken cancellationToken);

    Task ReleaseAsync(string pluginTypeId, CancellationToken cancellationToken);
}
