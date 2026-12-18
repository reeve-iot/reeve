namespace Reeve.PluginHost.Envelope;

internal interface IScopeHost
{
    Task OpenAsync(ReadOnlyMemory<byte> opening, CancellationToken cancellationToken);

    Task CloseAsync(Guid bindingId, CancellationToken cancellationToken);
}

internal sealed class NoScopeHost : IScopeHost
{
    public static readonly NoScopeHost Instance = new();

    public Task OpenAsync(ReadOnlyMemory<byte> opening, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task CloseAsync(Guid bindingId, CancellationToken cancellationToken) => Task.CompletedTask;
}
