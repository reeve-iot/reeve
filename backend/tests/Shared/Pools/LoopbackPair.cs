using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Protocol.Tests;

public sealed class LoopbackPair : IAsyncDisposable
{
    private readonly CancellationTokenSource ended = new();

    public LoopbackPair(FakeTimeProvider? timeA = null, int maxInbound = int.MaxValue)
    {
        TimeA = timeA ?? new FakeTimeProvider();
        TimeB = new FakeTimeProvider();
        A = new LoopbackEnd(TimeA, ended.Token, maxInbound);
        B = new LoopbackEnd(TimeB, ended.Token, maxInbound);
        A.Peer = B;
        B.Peer = A;
    }

    public FakeTimeProvider TimeA { get; }

    public FakeTimeProvider TimeB { get; }

    public LoopbackEnd A { get; }

    public LoopbackEnd B { get; }

    public Task StartAsync()
    {
        A.Seal();
        B.Seal();
        return Task.CompletedTask;
    }

    public async Task StopAAsync() => await ended.CancelAsync();

    public ValueTask DisposeAsync()
    {
        ended.Dispose();
        return ValueTask.CompletedTask;
    }
}

public sealed class LoopbackEnd : IPoolCaller, IPoolHandlers
{
    private readonly PoolHandlerRegistry handlers = new();
    private readonly EnvelopeDispatcher dispatcher;
    private readonly CancellationToken ended;
    private readonly TimeProvider clock;
    private readonly Dictionary<string, Task> lanes = [];

    internal LoopbackEnd(TimeProvider clock, CancellationToken ended, int maxInbound)
    {
        this.clock = clock;
        this.ended = ended;
        dispatcher = new EnvelopeDispatcher(handlers, clock, NullLogger.Instance, maxInbound);
    }

    internal LoopbackEnd Peer { get; set; } = null!;

    public CancellationToken Ended => ended;

    public void Handle(string target, PoolRequestHandler handler) => handlers.Handle(target, handler);

    internal void Seal() => handlers.Seal();

    public Task<TResponse> CallAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        PoolCallOptions options,
        CancellationToken cancellationToken) =>
        CallAsync(
            target,
            request,
            requestInfo,
            responseInfo,
            options.Deadline,
            MetaOf(options),
            cancellationToken,
            options.Lane);

    public Task<TResponse> CallAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo) =>
        CallAsync(target, request, requestInfo, responseInfo, null, null, CancellationToken.None);

    private static Dictionary<string, string> MetaOf(PoolCallOptions options)
    {
        var meta = new Dictionary<string, string>();
        if (options.Binding is { } binding)
        {
            meta[PoolRequestMeta.Binding] = binding.ToString("N");
        }

        if (options.Lane is { } lane)
        {
            meta[PoolRequestMeta.Lane] = lane;
        }

        return meta;
    }

    public async Task<TResponse> CallAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        TimeSpan? deadline,
        IReadOnlyDictionary<string, string>? meta,
        CancellationToken cancellationToken,
        string? lane = null)
    {
        Task? previous = null;
        TaskCompletionSource? mine = null;
        if (lane is not null)
        {
            mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (lanes)
            {
                previous = lanes.GetValueOrDefault(lane);
                lanes[lane] = mine.Task;
            }
        }

        try
        {
            if (previous is not null)
            {
                await previous.ConfigureAwait(false);
            }

            return await SendAsync(target, request, requestInfo, responseInfo, deadline, meta, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            mine?.TrySetResult();
        }
    }

    private async Task<TResponse> SendAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        TimeSpan? deadline,
        IReadOnlyDictionary<string, string>? meta,
        CancellationToken cancellationToken)
    {
        if (ended.IsCancellationRequested)
        {
            throw new PoolCallException(PoolCallCodes.SessionEnded, "The session ended.");
        }

        var expiry = deadline is { } span ? new CancellationTokenSource(span, clock) : new CancellationTokenSource();
        var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, ended, expiry.Token);
        EnvelopeOutcome outcome;
        try
        {
            var context = new PoolRequestContext(target, meta ?? new Dictionary<string, string>());
            var payload = Write(request, requestInfo);
            var token = linked.Token;
            var handling = Task.Run(() => Peer.dispatcher.RunAsync(context, payload, deadline, token));
            _ = handling.ContinueWith(
                _ => ThreadPool.QueueUserWorkItem(_ =>
                {
                    linked.Dispose();
                    expiry.Dispose();
                }),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            outcome = await handling.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (expiry.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new PoolCallException(PoolCallCodes.DeadlineExceeded, "The request exceeded its deadline.");
        }
        catch (OperationCanceledException) when (ended.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new PoolCallException(PoolCallCodes.SessionEnded, "The session ended.");
        }

        return outcome switch
        {
            EnvelopeOutcome.Ok ok => Read(ok.Payload, responseInfo),
            EnvelopeOutcome.Failed failed => throw failed.ToException(),
            _ => throw new InvalidOperationException("Unknown outcome."),
        };
    }

    private static byte[] Write<TRequest>(TRequest request, JsonTypeInfo<TRequest> requestInfo)
    {
        try
        {
            return JsonSerializer.SerializeToUtf8Bytes(request, requestInfo);
        }
        catch (JsonException exception)
        {
            throw PoolPayloadFaults.Unwritable(PoolCallCodes.MalformedRequest, "request", requestInfo.Type, exception);
        }
    }

    private static TResponse Read<TResponse>(ReadOnlyMemory<byte> payload, JsonTypeInfo<TResponse> responseInfo)
    {
        try
        {
            return JsonSerializer.Deserialize(payload.Span, responseInfo) ?? throw new PoolCallException(PoolCallCodes.MalformedResponse, "The response payload is empty.");
        }
        catch (JsonException)
        {
            throw new PoolCallException(PoolCallCodes.MalformedResponse, "The response payload does not fit the expected type.");
        }
    }
}
