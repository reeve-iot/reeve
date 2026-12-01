using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Protocol.Frames;
using Reeve.PluginHost.Protocol.Messages;

namespace Reeve.PluginHost.Protocol.Session;

public sealed partial class PoolSession : IAsyncDisposable
{
    private const int NotStarted = 0;
    private const int Running = 1;
    private const int Ended = 2;

    private const string HandlerFailedMessage = "The handler failed.";

    private static readonly JsonElement NullElement = JsonDocument.Parse("null").RootElement.Clone();
    private static readonly IReadOnlyDictionary<string, string> NoMeta = new Dictionary<string, string>();

    private readonly Stream input;
    private readonly Stream output;
    private readonly PoolSessionOptions options;
    private readonly TimeProvider timeProvider;
    private readonly ILogger logger;
    private readonly Dictionary<string, PoolRequestHandler> handlers = [];
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> pending = new();
    private readonly ConcurrentDictionary<long, InboundCall> inbound = new();
    private readonly SemaphoreSlim writeLock = new(1, 1);
    private readonly CancellationTokenSource sessionCancellation = new();
    private int state = NotStarted;
    private int inboundCount;
    private long lastRequestId;

    public PoolSession(Stream input, Stream output, PoolSessionOptions options, TimeProvider timeProvider, ILogger logger)
    {
        this.input = input;
        this.output = output;
        this.options = options;
        this.timeProvider = timeProvider;
        this.logger = logger;
    }

    public void Handle(string target, PoolRequestHandler handler)
    {
        lock (handlers)
        {
            if (Volatile.Read(ref state) != NotStarted)
            {
                throw new InvalidOperationException("Handlers must be registered before the session runs.");
            }

            if (!handlers.TryAdd(target, handler))
            {
                throw new ArgumentException($"A handler for '{target}' is already registered.", nameof(target));
            }
        }
    }

    public void Handle<TRequest, TResponse>(
        string target,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        Func<TRequest, PoolRequestContext, CancellationToken, Task<TResponse>> handler) =>
        Handle(target, async (context, payload, cancellationToken) =>
        {
            var request = payload.Deserialize(requestInfo)
                ?? throw new PoolCallException(PoolCallCodes.HandlerFailed, "The request payload is empty.");
            var response = await handler(request, context, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.SerializeToElement(response, responseInfo);
        });

    public async Task<PoolSessionEnd> RunAsync(CancellationToken cancellationToken)
    {
        lock (handlers)
        {
            if (Interlocked.CompareExchange(ref state, Running, NotStarted) != NotStarted)
            {
                throw new InvalidOperationException("The session has already run.");
            }
        }

        await using var registration = cancellationToken.Register(sessionCancellation.Cancel);
        try
        {
            while (true)
            {
                var frame = await PoolFrameCodec.ReadAsync(input, sessionCancellation.Token).ConfigureAwait(false);
                if (frame is null)
                {
                    return PoolSessionEnd.PeerClosed;
                }

                switch (frame.Value.Kind)
                {
                    case PoolFrameKind.Request:
                        Dispatch(PoolProtocolJson.FromFrame(frame.Value, PoolProtocolJson.Default.PoolRequest));
                        break;
                    case PoolFrameKind.Response:
                        Complete(PoolProtocolJson.FromFrame(frame.Value, PoolProtocolJson.Default.PoolResponse));
                        break;
                    case PoolFrameKind.Cancel:
                        Cancel(PoolProtocolJson.FromFrame(frame.Value, PoolProtocolJson.Default.PoolCancel).Id);
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (sessionCancellation.IsCancellationRequested)
        {
            return PoolSessionEnd.Closed;
        }
        finally
        {
            End();
        }
    }

    public async Task<JsonElement> CallAsync(
        string target,
        JsonElement payload,
        TimeSpan? deadline = null,
        IReadOnlyDictionary<string, string>? meta = null,
        CancellationToken cancellationToken = default)
    {
        if (deadline is { } limit && limit <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(deadline), "A deadline must be positive.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var id = Interlocked.Increment(ref lastRequestId);
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = completion;
        ITimer? timer = null;
        try
        {
            if (Volatile.Read(ref state) != Running)
            {
                throw SessionEnded();
            }

            await using var registration = cancellationToken.Register(() =>
            {
                if (pending.TryRemove(id, out var removed))
                {
                    removed.TrySetCanceled(cancellationToken);
                    _ = SendCancelAsync(id);
                }
            });

            if (deadline is { } timeout)
            {
                timer = timeProvider.CreateTimer(
                    _ =>
                    {
                        if (pending.TryRemove(id, out var removed))
                        {
                            removed.TrySetException(new PoolCallException(PoolCallCodes.DeadlineExceeded, "The call exceeded its deadline."));
                            _ = SendCancelAsync(id);
                        }
                    },
                    null,
                    timeout,
                    Timeout.InfiniteTimeSpan);
            }

            var request = new PoolRequest(id, target, payload, deadline is { } sent ? DeadlineMilliseconds(sent) : null, meta);
            await SendAsync(PoolFrameKind.Request, request, PoolProtocolJson.Default.PoolRequest).ConfigureAwait(false);
            return await completion.Task.ConfigureAwait(false);
        }
        finally
        {
            pending.TryRemove(id, out _);
            if (timer is not null)
            {
                await timer.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    public async Task<TResponse> CallAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        TimeSpan? deadline = null,
        IReadOnlyDictionary<string, string>? meta = null,
        CancellationToken cancellationToken = default)
    {
        var payload = JsonSerializer.SerializeToElement(request, requestInfo);
        var response = await CallAsync(target, payload, deadline, meta, cancellationToken).ConfigureAwait(false);
        return response.Deserialize(responseInfo)
            ?? throw new PoolCallException(PoolCallCodes.HandlerFailed, "The response payload is empty.");
    }

    public async ValueTask DisposeAsync()
    {
        End();
        await Task.WhenAll(inbound.Values.Select(call => call.Done.Task)).ConfigureAwait(false);
        writeLock.Dispose();
    }

    private static int DeadlineMilliseconds(TimeSpan deadline) =>
        (int)Math.Min(Math.Ceiling(deadline.TotalMilliseconds), int.MaxValue);

    private static PoolCallException SessionEnded() =>
        new(PoolCallCodes.SessionEnded, "The session has ended.");

    private void End()
    {
        Interlocked.Exchange(ref state, Ended);
        sessionCancellation.Cancel();
        foreach (var call in inbound.Values)
        {
            call.Cancellation.Cancel();
        }

        foreach (var id in pending.Keys)
        {
            if (pending.TryRemove(id, out var removed))
            {
                removed.TrySetException(SessionEnded());
            }
        }
    }

    private void Complete(PoolResponse response)
    {
        if (!pending.TryRemove(response.Id, out var completion))
        {
            return;
        }

        if (response.Ok)
        {
            completion.TrySetResult(response.Payload ?? NullElement);
            return;
        }

        var error = response.Error ?? new PoolError(PoolCallCodes.HandlerFailed, HandlerFailedMessage);
        completion.TrySetException(new PoolCallException(error.Code, error.Message));
    }

    private void Cancel(long id)
    {
        if (inbound.TryGetValue(id, out var call))
        {
            call.Cancellation.Cancel();
        }
    }

    private void Dispatch(PoolRequest request)
    {
        PoolRequestHandler? handler;
        lock (handlers)
        {
            handlers.TryGetValue(request.Target, out handler);
        }

        if (handler is null)
        {
            _ = RespondAsync(PoolResponses.Failed(request.Id, PoolCallCodes.TargetUnknown, $"No handler is registered for '{request.Target}'."));
            return;
        }

        if (Interlocked.Increment(ref inboundCount) > options.MaxConcurrentInbound)
        {
            Interlocked.Decrement(ref inboundCount);
            _ = RespondAsync(PoolResponses.Failed(request.Id, PoolCallCodes.Busy, "The session is handling too many requests."));
            return;
        }

        var call = new InboundCall();
        if (!inbound.TryAdd(request.Id, call))
        {
            Interlocked.Decrement(ref inboundCount);
            throw new PoolProtocolException("request_id_duplicate", $"Request {request.Id} is already being handled.");
        }

        if (request.DeadlineMs is { } deadlineMs)
        {
            call.Timer = timeProvider.CreateTimer(
                _ =>
                {
                    call.DeadlineExpired = true;
                    call.Cancellation.Cancel();
                },
                null,
                TimeSpan.FromMilliseconds(deadlineMs),
                Timeout.InfiniteTimeSpan);
        }

        var context = new PoolRequestContext(request.Target, request.Meta ?? NoMeta);
        _ = Task.Run(() => HandleAsync(request, call, handler, context));
    }

    private async Task HandleAsync(PoolRequest request, InboundCall call, PoolRequestHandler handler, PoolRequestContext context)
    {
        try
        {
            PoolResponse? response;
            try
            {
                var result = await handler(context, request.Payload, call.Cancellation.Token).ConfigureAwait(false);
                response = new PoolResponse(request.Id, true, result, null);
            }
            catch (PoolCallException exception)
            {
                response = PoolResponses.Failed(request.Id, exception.Code, exception.Message);
            }
            catch (Exception exception) when (!call.Cancellation.IsCancellationRequested)
            {
                LogHandlerFailed(logger, exception, request.Target);
                response = PoolResponses.Failed(request.Id, PoolCallCodes.HandlerFailed, HandlerFailedMessage);
            }
            catch (Exception)
            {
                response = null;
            }

            if (call.Cancellation.IsCancellationRequested)
            {
                response = call.DeadlineExpired
                    ? PoolResponses.Failed(request.Id, PoolCallCodes.DeadlineExceeded, "The request exceeded its deadline.")
                    : null;
            }

            if (response is not null)
            {
                await RespondAsync(response).ConfigureAwait(false);
            }
        }
        finally
        {
            inbound.TryRemove(request.Id, out _);
            Interlocked.Decrement(ref inboundCount);
            if (call.Timer is not null)
            {
                await call.Timer.DisposeAsync().ConfigureAwait(false);
            }

            call.Done.SetResult();
        }
    }

    private async Task RespondAsync(PoolResponse response)
    {
        try
        {
            await SendAsync(PoolFrameKind.Response, response, PoolProtocolJson.Default.PoolResponse).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException)
        {
            LogResponseNotSent(logger, response.Id);
        }
    }

    private async Task SendCancelAsync(long id)
    {
        try
        {
            await SendAsync(PoolFrameKind.Cancel, new PoolCancel(id), PoolProtocolJson.Default.PoolCancel).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException)
        {
            LogResponseNotSent(logger, id);
        }
    }

    private async Task SendAsync<T>(PoolFrameKind kind, T message, JsonTypeInfo<T> typeInfo)
    {
        var frame = PoolProtocolJson.ToFrame(kind, message, typeInfo);
        await writeLock.WaitAsync(sessionCancellation.Token).ConfigureAwait(false);
        try
        {
            await PoolFrameCodec.WriteAsync(output, frame, sessionCancellation.Token).ConfigureAwait(false);
        }
        finally
        {
            writeLock.Release();
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The handler for pool target {Target} failed.")]
    private static partial void LogHandlerFailed(ILogger logger, Exception exception, string target);

    [LoggerMessage(Level = LogLevel.Debug, Message = "A frame for request {Id} was not sent because the session is closing.")]
    private static partial void LogResponseNotSent(ILogger logger, long id);

    private sealed class InboundCall
    {
        public CancellationTokenSource Cancellation { get; } = new();
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ITimer? Timer { get; set; }
        public volatile bool DeadlineExpired;
    }

    private static class PoolResponses
    {
        public static PoolResponse Failed(long id, string code, string message) =>
            new(id, false, null, new PoolError(code, message));
    }
}
