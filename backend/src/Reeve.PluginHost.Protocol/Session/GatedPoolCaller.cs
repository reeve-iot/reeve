using System.Text.Json.Serialization.Metadata;

namespace Reeve.PluginHost.Protocol.Session;

public sealed class GatedPoolCaller : IPoolCaller, IDisposable
{
    private readonly PoolSession session;
    private readonly SemaphoreSlim gate;
    private readonly CancellationTokenSource closed = new();

    public GatedPoolCaller(PoolSession session, int maxOutstanding = PoolCallLimits.MaxOutstanding)
    {
        if (maxOutstanding < 1 || maxOutstanding >= new PoolSessionOptions().MaxConcurrentInbound)
        {
            throw new ArgumentOutOfRangeException(nameof(maxOutstanding), "The limit must be at least one and below the default inbound limit of the peer.");
        }

        this.session = session;
        gate = new SemaphoreSlim(maxOutstanding, maxOutstanding);
    }

    public async Task<TResponse> CallAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        PoolCallOptions options,
        CancellationToken cancellationToken)
    {
        await EnterAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            IReadOnlyDictionary<string, string>? meta = options.Lane is { } lane
                ? new Dictionary<string, string> { [PoolRequestMeta.Lane] = lane }
                : null;
            return await session.CallAsync(target, request, requestInfo, responseInfo, options.Deadline, meta, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public void Dispose() => closed.Cancel();

    private async Task EnterAsync(CancellationToken cancellationToken)
    {
        if (closed.IsCancellationRequested)
        {
            throw Ended();
        }

        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, closed.Token);
        try
        {
            await gate.WaitAsync(waiting.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (closed.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw Ended();
        }

        if (closed.IsCancellationRequested)
        {
            gate.Release();
            throw Ended();
        }
    }

    private static PoolCallException Ended() => new(PoolCallCodes.SessionEnded, "The session has ended.");
}
