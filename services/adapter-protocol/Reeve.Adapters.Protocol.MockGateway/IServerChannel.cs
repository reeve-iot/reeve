namespace Reeve.Adapters.Protocol.MockGateway;

internal interface IServerChannel : IAsyncDisposable
{
    Task SendAsync(ReadOnlyMemory<byte> utf8Frame, CancellationToken cancellationToken);

    Task<byte[]?> ReceiveAsync(CancellationToken cancellationToken);

    Task ForceCloseAsync();
}
