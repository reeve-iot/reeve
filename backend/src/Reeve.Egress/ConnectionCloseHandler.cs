namespace Reeve.Egress;

internal sealed class ConnectionCloseHandler : HttpMessageHandler
{
    private readonly HttpMessageInvoker pooled;
    private readonly HttpMessageInvoker singleUse;

    public ConnectionCloseHandler(Func<SocketsHttpHandler> build)
        : this(build, static sockets => sockets)
    {
    }

    public ConnectionCloseHandler(Func<SocketsHttpHandler> build, Func<SocketsHttpHandler, HttpMessageHandler> transport)
    {
        var reused = build();
        var unpooled = build();
        unpooled.PooledConnectionLifetime = TimeSpan.Zero;
        Sockets = [reused, unpooled];
        pooled = new HttpMessageInvoker(transport(reused));
        singleUse = new HttpMessageInvoker(transport(unpooled));
    }

    internal IReadOnlyList<SocketsHttpHandler> Sockets { get; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        For(request).SendAsync(request, cancellationToken);

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken) =>
        For(request).Send(request, cancellationToken);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            pooled.Dispose();
            singleUse.Dispose();
        }

        base.Dispose(disposing);
    }

    private HttpMessageInvoker For(HttpRequestMessage request) =>
        request.Headers.ConnectionClose == true ? singleUse : pooled;
}
