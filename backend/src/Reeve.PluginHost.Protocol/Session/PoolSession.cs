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
    private const int Finished = 2;
    private const int NotEnded = -1;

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
    private readonly Dictionary<string, Queue<QueuedRequest>> lanes = [];
    private readonly SemaphoreSlim writeLock = new(1, 1);
    private readonly CancellationTokenSource sessionCancellation = new();
    private readonly CancellationTokenSource endedCancellation = new();
    private int state = NotStarted;
    private int endReason = NotEnded;
    private int heartbeatQueued;
    private int endedSignalled;
    private int frameArrivingAtLoss;
    private int inboundCount;
    private long lastRequestId;

    public PoolSession(Stream input, Stream output, PoolSessionOptions options, TimeProvider timeProvider, ILogger logger)
    {
        if (options.HeartbeatInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "The heartbeat interval must be positive.");
        }

        if (options.LivenessTimeout < options.HeartbeatInterval * 2)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "The liveness timeout must be at least twice the heartbeat interval.");
        }

        if (options.MaxConcurrentInbound < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "At least one concurrent inbound request must be allowed.");
        }

        if (options.DisposeDrainTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "The dispose drain timeout must be positive.");
        }

        this.input = input;
        this.output = output;
        this.options = options;
        this.timeProvider = timeProvider;
        this.logger = logger;
    }

    public CancellationToken Ended => endedCancellation.Token;

    public bool LivenessLostWhileFrameArriving =>
        Volatile.Read(ref endReason) == (int)PoolSessionEnd.LivenessLost && Volatile.Read(ref frameArrivingAtLoss) == 1;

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
            var request = DeserializeRequest(payload, requestInfo);
            var response = await handler(request, context, cancellationToken).ConfigureAwait(false);
            try
            {
                return JsonSerializer.SerializeToElement(response, responseInfo);
            }
            catch (JsonException exception)
            {
                throw Unwritable(PoolCallCodes.MalformedResponse, "response", responseInfo.Type, exception);
            }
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

        await using var registration = cancellationToken.Register(() => End(PoolSessionEnd.Closed));
        await using var heartbeat = timeProvider.CreateTimer(_ => SendHeartbeat(), null, options.HeartbeatInterval, options.HeartbeatInterval);
        var counting = new FrameCountingStream(input);
        await using var liveness = timeProvider.CreateTimer(
            _ =>
            {
                Volatile.Write(ref frameArrivingAtLoss, counting.BytesOfUnfinishedFrame > 0 ? 1 : 0);
                End(PoolSessionEnd.LivenessLost);
            },
            null,
            options.LivenessTimeout,
            Timeout.InfiniteTimeSpan);
        try
        {
            End(await ReadFramesAsync(liveness, counting).ConfigureAwait(false));
        }
        finally
        {
            End(PoolSessionEnd.Closed);
        }

        return (PoolSessionEnd)Volatile.Read(ref endReason);
    }

    private async Task<PoolSessionEnd> ReadFramesAsync(ITimer liveness, FrameCountingStream counting)
    {
        try
        {
            while (true)
            {
                var frame = await PoolFrameCodec.ReadAsync(counting, sessionCancellation.Token).ConfigureAwait(false);
                counting.FrameFinished();
                if (frame is null)
                {
                    return PoolSessionEnd.PeerClosed;
                }

                liveness.Change(options.LivenessTimeout, Timeout.InfiniteTimeSpan);
                switch (frame.Value.Kind)
                {
                    case PoolFrameKind.Request:
                        await DispatchAsync(PoolProtocolJson.FromFrame(frame.Value, PoolProtocolJson.Default.PoolRequest)).ConfigureAwait(false);
                        break;
                    case PoolFrameKind.Response:
                        Complete(PoolProtocolJson.FromFrame(frame.Value, PoolProtocolJson.Default.PoolResponse));
                        break;
                    case PoolFrameKind.Cancel:
                        Cancel(PoolProtocolJson.FromFrame(frame.Value, PoolProtocolJson.Default.PoolCancel).Id);
                        break;
                    case PoolFrameKind.Heartbeat:
                        break;
                    default:
                        throw new PoolProtocolException("frame_unexpected", $"A {frame.Value.Kind} frame is not valid after the handshake.");
                }
            }
        }
        catch (OperationCanceledException) when (sessionCancellation.IsCancellationRequested)
        {
            return PoolSessionEnd.Closed;
        }
        catch (PoolProtocolException exception)
        {
            LogProtocolError(logger, exception.Code, PoolCallLimits.CutMessage(exception.Message));
            return PoolSessionEnd.ProtocolError;
        }
        catch (Exception exception) when (PoolConnectionLoss.IsLostReadingOrAborted(exception, input, sessionCancellation.Token))
        {
            return sessionCancellation.IsCancellationRequested ? PoolSessionEnd.Closed : PoolSessionEnd.PeerClosed;
        }
        catch (Exception exception)
        {
            LogReaderFailed(logger, exception);
            return PoolSessionEnd.ProtocolError;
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
        var call = new OutboundCall(Interlocked.Increment(ref lastRequestId));
        pending[call.Id] = call.Completion;
        ITimer? timer = null;
        try
        {
            if (Volatile.Read(ref state) != Running)
            {
                throw SessionEnded();
            }

            await using var registration = cancellationToken.Register(() =>
            {
                if (pending.TryRemove(call.Id, out var removed))
                {
                    call.Abandoned.Cancel();
                    _ = SendCancelAsync(call);
                    removed.TrySetCanceled(cancellationToken);
                }
            });

            if (deadline is { } timeout)
            {
                timer = timeProvider.CreateTimer(
                    _ =>
                    {
                        if (pending.TryRemove(call.Id, out var removed))
                        {
                            call.Abandoned.Cancel();
                            _ = SendCancelAsync(call);
                            removed.TrySetException(new PoolCallException(PoolCallCodes.DeadlineExceeded, "The call exceeded its deadline."));
                        }
                    },
                    null,
                    timeout,
                    Timeout.InfiniteTimeSpan);
            }

            var request = new PoolRequest(call.Id, target, payload, deadline is { } sent ? DeadlineMilliseconds(sent) : null, meta);
            _ = SendRequestAsync(call, request);
            return await call.Completion.Task.ConfigureAwait(false);
        }
        finally
        {
            pending.TryRemove(call.Id, out _);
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
        JsonElement payload;
        try
        {
            payload = JsonSerializer.SerializeToElement(request, requestInfo);
        }
        catch (JsonException exception)
        {
            throw Unwritable(PoolCallCodes.MalformedRequest, "request", requestInfo.Type, exception);
        }

        var response = await CallAsync(target, payload, deadline, meta, cancellationToken).ConfigureAwait(false);
        try
        {
            return response.Deserialize(responseInfo)
                ?? throw new PoolCallException(PoolCallCodes.MalformedResponse, "The response payload is empty.");
        }
        catch (JsonException)
        {
            throw new PoolCallException(PoolCallCodes.MalformedResponse, "The response payload does not fit the expected type.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        End(PoolSessionEnd.Closed);
        try
        {
            await Task.WhenAll(inbound.Values.Select(call => call.Done.Task))
                .WaitAsync(options.DisposeDrainTimeout, timeProvider, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            LogDrainTimedOut(logger);
        }
    }

    private static TRequest DeserializeRequest<TRequest>(JsonElement payload, JsonTypeInfo<TRequest> requestInfo)
    {
        try
        {
            return payload.Deserialize(requestInfo)
                ?? throw new PoolCallException(PoolCallCodes.MalformedRequest, "The request payload is empty.");
        }
        catch (JsonException)
        {
            throw new PoolCallException(PoolCallCodes.MalformedRequest, "The request payload does not fit the expected type.");
        }
    }

    private static PoolCallException Unwritable(string code, string kind, Type type, JsonException exception) =>
        new(code, PoolCallLimits.CutMessage($"The {kind} of type {type.Name} cannot be written at {exception.Path ?? "$"}: {exception.Message}"));

    private static int DeadlineMilliseconds(TimeSpan deadline) =>
        (int)Math.Min(Math.Ceiling(deadline.TotalMilliseconds), int.MaxValue);

    private static PoolCallException SessionEnded() =>
        new(PoolCallCodes.SessionEnded, "The session has ended.");

    private void End(PoolSessionEnd reason)
    {
        Interlocked.CompareExchange(ref endReason, (int)reason, NotEnded);
        SignalEnded();
        Interlocked.Exchange(ref state, Finished);
        sessionCancellation.Cancel();
        foreach (var id in pending.Keys)
        {
            if (pending.TryRemove(id, out var removed))
            {
                removed.TrySetException(SessionEnded());
            }
        }

        foreach (var call in inbound.Values)
        {
            CancelHandler(call);
        }
    }

    private void SignalEnded()
    {
        if (Interlocked.Exchange(ref endedSignalled, 1) == 0)
        {
            _ = CancelEndedAsync();
        }
    }

    private async Task CancelEndedAsync()
    {
        try
        {
            await endedCancellation.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogEndedCancellationFailed(logger, exception);
        }
    }

    private void CancelHandler(InboundCall call) => _ = CancelHandlerAsync(call);

    private async Task CancelHandlerAsync(InboundCall call)
    {
        try
        {
            await call.Cancellation.CancelAsync().ConfigureAwait(false);
        }
        catch (AggregateException exception)
        {
            LogHandlerCancellationFailed(logger, exception);
        }
    }

    private void Complete(PoolResponse response)
    {
        if (response.Ok ? response.Error is not null : response.Error is null || response.Payload is not null)
        {
            throw new PoolProtocolException("response_shape_invalid", $"Response {response.Id} is not exactly one of an answer and an error.");
        }

        if (!pending.TryRemove(response.Id, out var completion))
        {
            return;
        }

        if (response.Ok)
        {
            completion.TrySetResult(response.Payload ?? NullElement);
            return;
        }

        var error = response.Error!;
        completion.TrySetException(new PoolCallException(
            PoolErrorLimits.CutCode(error.Code),
            PoolErrorLimits.Cut(error.Message, PoolCallLimits.MaxErrorMessageLength),
            PoolErrorLimits.CutData(error.Data)));
    }

    private void SendHeartbeat()
    {
        if (Interlocked.Exchange(ref heartbeatQueued, 1) == 0)
        {
            _ = SendHeartbeatAsync();
        }
    }

    private async Task SendHeartbeatAsync()
    {
        try
        {
            await WriteFrameAsync(new PoolFrame(PoolFrameKind.Heartbeat, ReadOnlyMemory<byte>.Empty), null, null, sessionCancellation.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (PoolConnectionLoss.IsLostOrCancelledWriting(exception, output))
        {
            LogHeartbeatNotSent(logger);
        }
        finally
        {
            Volatile.Write(ref heartbeatQueued, 0);
        }
    }

    private void Cancel(long id)
    {
        if (inbound.TryGetValue(id, out var call))
        {
            CancelHandler(call);
        }
    }

    private async Task DispatchAsync(PoolRequest request)
    {
        if (request.DeadlineMs is <= 0)
        {
            throw new PoolProtocolException("request_deadline_invalid", $"Request {request.Id} carries a deadline of {request.DeadlineMs} milliseconds.");
        }

        PoolRequestHandler? handler;
        lock (handlers)
        {
            handlers.TryGetValue(request.Target, out handler);
        }

        if (handler is null)
        {
            await RespondAsync(PoolResponses.Failed(request.Id, PoolCallCodes.TargetUnknown, $"No handler is registered for '{request.Target}'.")).ConfigureAwait(false);
            return;
        }

        if (Interlocked.Increment(ref inboundCount) > options.MaxConcurrentInbound)
        {
            Interlocked.Decrement(ref inboundCount);
            await RespondAsync(PoolResponses.Failed(request.Id, PoolCallCodes.Busy, "The session is handling too many requests.")).ConfigureAwait(false);
            return;
        }

        var call = new InboundCall();
        if (!inbound.TryAdd(request.Id, call))
        {
            Interlocked.Decrement(ref inboundCount);
            throw new PoolProtocolException("request_id_duplicate", $"Request {request.Id} is already being handled.");
        }

        try
        {
            if (Volatile.Read(ref state) == Finished)
            {
                await CancelHandlerAsync(call).ConfigureAwait(false);
            }

            if (request.DeadlineMs is { } deadlineMs)
            {
                call.Timer = timeProvider.CreateTimer(
                    _ =>
                    {
                        call.DeadlineExpired = true;
                        CancelHandler(call);
                    },
                    null,
                    TimeSpan.FromMilliseconds(deadlineMs),
                    Timeout.InfiniteTimeSpan);
            }

            var context = new PoolRequestContext(request.Target, request.Meta ?? NoMeta);
            var queued = new QueuedRequest(request, call, handler, context);
            if (request.Meta is not null && request.Meta.TryGetValue(PoolRequestMeta.Lane, out var lane))
            {
                Enqueue(lane, queued);
                return;
            }

            _ = Task.Run(() => HandleAsync(queued), CancellationToken.None);
        }
        catch
        {
            await FinishAsync(request.Id, call).ConfigureAwait(false);
            throw;
        }
    }

    private void Enqueue(string lane, QueuedRequest queued)
    {
        var startWorker = false;
        lock (lanes)
        {
            if (lanes.TryGetValue(lane, out var queue))
            {
                queue.Enqueue(queued);
            }
            else
            {
                lanes[lane] = new Queue<QueuedRequest>([queued]);
                startWorker = true;
            }
        }

        if (startWorker)
        {
            _ = Task.Run(() => RunLaneAsync(lane), CancellationToken.None);
        }
    }

    private async Task RunLaneAsync(string lane)
    {
        while (true)
        {
            QueuedRequest next;
            lock (lanes)
            {
                var queue = lanes[lane];
                if (!queue.TryDequeue(out next!))
                {
                    lanes.Remove(lane);
                    return;
                }
            }

            await HandleAsync(next).ConfigureAwait(false);
        }
    }

    private async Task HandleAsync(QueuedRequest queued)
    {
        var (request, call, handler, context) = queued;
        try
        {
            PoolResponse? response = null;
            if (!call.Cancellation.IsCancellationRequested)
            {
                try
                {
                    var result = await handler(context, request.Payload, call.Cancellation.Token).ConfigureAwait(false);
                    response = new PoolResponse(request.Id, true, result.ValueKind == JsonValueKind.Undefined ? NullElement : result, null);
                }
                catch (PoolCallException exception)
                {
                    response = PoolResponses.Failed(request.Id, exception.Code, exception.Message, exception.Data);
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
            }

            if (call.Cancellation.IsCancellationRequested)
            {
                response = call.DeadlineExpired
                    ? PoolResponses.Failed(request.Id, PoolCallCodes.DeadlineExceeded, "The request exceeded its deadline.")
                    : null;
            }

            FreeSlot(call);
            if (response is not null)
            {
                try
                {
                    await RespondAsync(response).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    LogResponseFailed(logger, exception, request.Target);
                }
            }
        }
        finally
        {
            await FinishAsync(request.Id, call).ConfigureAwait(false);
        }
    }

    private async Task FinishAsync(long id, InboundCall call)
    {
        inbound.TryRemove(id, out _);
        FreeSlot(call);
        if (call.Timer is not null)
        {
            await call.Timer.DisposeAsync().ConfigureAwait(false);
        }

        call.Done.SetResult();
    }

    private void FreeSlot(InboundCall call)
    {
        if (Interlocked.Exchange(ref call.SlotFreed, 1) == 0)
        {
            Interlocked.Decrement(ref inboundCount);
        }
    }

    private async Task RespondAsync(PoolResponse response)
    {
        try
        {
            try
            {
                await SendAsync(PoolFrameKind.Response, response, PoolProtocolJson.Default.PoolResponse).ConfigureAwait(false);
            }
            catch (PoolProtocolException) when (response.Ok)
            {
                var tooLarge = PoolResponses.Failed(
                    response.Id,
                    PoolCallCodes.ResponseTooLarge,
                    $"The response does not fit into a frame of {PoolFrameCodec.MaxFrameBytes} bytes.");
                await SendAsync(PoolFrameKind.Response, tooLarge, PoolProtocolJson.Default.PoolResponse).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (PoolConnectionLoss.IsLostOrCancelledWriting(exception, output))
        {
            LogResponseNotSent(logger, response.Id);
        }
    }

    private async Task SendRequestAsync(OutboundCall call, PoolRequest request)
    {
        try
        {
            var frame = PoolProtocolJson.ToFrame(PoolFrameKind.Request, request, PoolProtocolJson.Default.PoolRequest);
            if (frame.Payload.Length + 1 > PoolFrameCodec.MaxFrameBytes)
            {
                pending.TryRemove(call.Id, out _);
                call.Completion.TrySetException(new PoolCallException(
                    PoolCallCodes.RequestTooLarge,
                    $"The request does not fit into a frame of {PoolFrameCodec.MaxFrameBytes} bytes."));
                return;
            }

            using var wait = CancellationTokenSource.CreateLinkedTokenSource(sessionCancellation.Token, call.Abandoned.Token);
            await WriteFrameAsync(frame, () => !call.Abandoned.IsCancellationRequested, () => call.Written = true, wait.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (call.Abandoned.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            pending.TryRemove(call.Id, out _);
            call.Completion.TrySetException(PoolConnectionLoss.IsLostOrCancelledWriting(exception, output) ? SessionEnded() : exception);
        }
    }

    private async Task SendCancelAsync(OutboundCall call)
    {
        try
        {
            var frame = PoolProtocolJson.ToFrame(PoolFrameKind.Cancel, new PoolCancel(call.Id), PoolProtocolJson.Default.PoolCancel);
            await WriteFrameAsync(frame, () => call.Written, null, sessionCancellation.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (PoolConnectionLoss.IsLostOrCancelledWriting(exception, output))
        {
            LogResponseNotSent(logger, call.Id);
        }
    }

    private Task SendAsync<T>(PoolFrameKind kind, T message, JsonTypeInfo<T> typeInfo) =>
        WriteFrameAsync(PoolProtocolJson.ToFrame(kind, message, typeInfo), null, null, sessionCancellation.Token);

    private async Task WriteFrameAsync(PoolFrame frame, Func<bool>? shouldWrite, Action? written, CancellationToken waitToken)
    {
        try
        {
            await writeLock.WaitAsync(waitToken).ConfigureAwait(false);
            try
            {
                if (shouldWrite is not null && !shouldWrite())
                {
                    return;
                }

                await PoolFrameCodec.WriteAsync(output, frame, sessionCancellation.Token).ConfigureAwait(false);
                written?.Invoke();
            }
            finally
            {
                writeLock.Release();
            }
        }
        catch (Exception exception) when (PoolConnectionLoss.IsLostWriting(exception, output) || (exception is OperationCanceledException && !waitToken.IsCancellationRequested && !sessionCancellation.IsCancellationRequested))
        {
            End(PoolSessionEnd.PeerClosed);
            throw;
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The handler for pool target {Target} failed.")]
    private static partial void LogHandlerFailed(ILogger logger, Exception exception, string target);

    [LoggerMessage(Level = LogLevel.Error, Message = "The answer to a request for pool target {Target} could not be sent.")]
    private static partial void LogResponseFailed(ILogger logger, Exception exception, string target);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Disposing the session stopped waiting for handlers that did not end.")]
    private static partial void LogDrainTimedOut(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "A cancellation callback registered by a pool handler threw.")]
    private static partial void LogHandlerCancellationFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A callback registered on the end of the session threw.")]
    private static partial void LogEndedCancellationFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The session ended with a protocol error {Code}: {Detail}")]
    private static partial void LogProtocolError(ILogger logger, string code, string? detail);

    [LoggerMessage(Level = LogLevel.Error, Message = "Reading a frame failed unexpectedly and the session ended with a protocol error.")]
    private static partial void LogReaderFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "A heartbeat was not sent because the session is closing.")]
    private static partial void LogHeartbeatNotSent(ILogger logger);

    [LoggerMessage(Level = LogLevel.Debug, Message = "A frame for request {Id} was not sent because the session is closing.")]
    private static partial void LogResponseNotSent(ILogger logger, long id);

    private sealed class OutboundCall(long id)
    {
        public long Id { get; } = id;
        public TaskCompletionSource<JsonElement> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationTokenSource Abandoned { get; } = new();
        public volatile bool Written;
    }

    private sealed record QueuedRequest(PoolRequest Request, InboundCall Call, PoolRequestHandler Handler, PoolRequestContext Context);

    private sealed class InboundCall
    {
        public CancellationTokenSource Cancellation { get; } = new();
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ITimer? Timer { get; set; }
        public volatile bool DeadlineExpired;
        public int SlotFreed;
    }

    private static class PoolResponses
    {
        public static PoolResponse Failed(long id, string code, string message, IReadOnlyDictionary<string, string>? data = null) =>
            new(id, false, null, new PoolError(
                PoolErrorLimits.Cut(code, PoolCallLimits.MaxErrorCodeLength),
                PoolErrorLimits.Cut(message, PoolCallLimits.MaxErrorMessageLength),
                PoolErrorLimits.CutData(data)));
    }
}
