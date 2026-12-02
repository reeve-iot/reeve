using System.Text.Json.Serialization.Metadata;

namespace Reeve.PluginHost.Protocol.Session;

public sealed class GatedPoolCaller : IPoolCaller, IDisposable
{
    private readonly PoolSession session;
    private readonly SemaphoreSlim gate;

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
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            IReadOnlyDictionary<string, string>? meta = options.Lane is { } lane
                ? new Dictionary<string, string> { [PoolRequestMeta.Lane] = lane }
                : null;
            return await session.CallAsync(target, request, requestInfo, responseInfo, options.Deadline, meta, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Release();
        }
    }

    public void Dispose() => gate.Dispose();

    private void Release()
    {
        try
        {
            gate.Release();
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
