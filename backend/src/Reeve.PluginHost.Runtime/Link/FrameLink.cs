using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Link;

internal sealed partial class FrameLink(Stream stream, ILinkReceiver receiver, TimeProvider clock, ILogger logger, LinkLimits? limits = null) : IPoolCaller, IDisposable
{
    public static readonly TimeSpan AnswerMargin = TimeSpan.FromSeconds(2);

    private const int BusyBytes = 8 << 20;

    private static readonly IReadOnlyDictionary<string, string> NoMeta = new Dictionary<string, string>();

    private readonly ConcurrentDictionary<long, TaskCompletionSource<EnvelopeOutcome>> waiting = new();
    private readonly ConcurrentDictionary<long, CancellationTokenSource> serving = new();
    private readonly Channel<byte[]> outgoing = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource ended = new();
    private readonly LinkLimits limits = limits ?? LinkLimits.None;
    private long lastId;
    private long pendingBytes;
    private long servedBytes;
    private int served;

    public bool HasEnded => ended.IsCancellationRequested;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        await using var stopping = cancellationToken.Register(Dispose).ConfigureAwait(false);
        var writing = WriteFramesAsync();
        await ReadFramesAsync().ConfigureAwait(false);
        Dispose();
        await writing.ConfigureAwait(false);
        await stream.DisposeAsync().ConfigureAwait(false);
    }

    public void Close() => outgoing.Writer.TryComplete();

    public void Dispose()
    {
        ended.Cancel();
        Close();
        foreach (var answer in waiting.Values)
        {
            answer.TrySetResult(Gone());
        }

        GiveUpServed();
    }

    public void Post(string target, ReadOnlyMemory<byte> payload, IReadOnlyDictionary<string, string>? meta = null) =>
        Send(new LinkHeader(LinkFrameKind.Post, Target: target, Meta: meta), payload);

    public void PostUnlessBusy(string target, ReadOnlyMemory<byte> payload)
    {
        if (Interlocked.Read(ref pendingBytes) < BusyBytes)
        {
            Post(target, payload);
        }
    }

    public void GiveUpServed()
    {
        foreach (var call in serving.Values)
        {
            call.Cancel();
        }
    }

    public async Task<TResponse> CallAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        PoolCallOptions options,
        CancellationToken cancellationToken) =>
        await SendAsync(target, Write(request, requestInfo), options, null, cancellationToken).ConfigureAwait(false) switch
        {
            EnvelopeOutcome.Ok ok => Read(ok.Payload, responseInfo),
            EnvelopeOutcome.Failed failed => throw failed.ToException(),
            var outcome => throw new InvalidOperationException($"The envelope outcome {outcome.GetType().Name} is not a known case."),
        };

    public async Task<EnvelopeOutcome> SendAsync(string target, ReadOnlyMemory<byte> payload, PoolCallOptions options, IReadOnlyDictionary<string, string>? meta, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (payload.Length > PoolPayloadLimits.MaxEnvelopeBytes)
        {
            return EnvelopeOutcome.Failed.Of(PoolCallCodes.RequestTooLarge, $"The request does not fit into one call of {PoolPayloadLimits.MaxEnvelopeBytes} bytes.");
        }

        var id = Interlocked.Increment(ref lastId);
        var answer = new TaskCompletionSource<EnvelopeOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        waiting[id] = answer;
        try
        {
            if (!Send(new LinkHeader(LinkFrameKind.Call, id, target, meta, LinkOptions.Of(options)), payload))
            {
                return Gone();
            }

            return await (options.Deadline is { } deadline
                ? answer.Task.WaitAsync(deadline + AnswerMargin, clock, cancellationToken)
                : answer.Task.WaitAsync(cancellationToken)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Send(new LinkHeader(LinkFrameKind.Cancel, id), default);
            return EnvelopeOutcome.Failed.Of(PoolCallCodes.DeadlineExceeded, "The other side of the link did not answer in time.");
        }
        catch (OperationCanceledException)
        {
            Send(new LinkHeader(LinkFrameKind.Cancel, id), default);
            throw;
        }
        finally
        {
            waiting.TryRemove(id, out _);
        }
    }

    private static EnvelopeOutcome.Failed Gone() =>
        EnvelopeOutcome.Failed.Of(PoolCallCodes.SessionEnded, "The other side of the link is gone.");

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
            return JsonSerializer.Deserialize(payload.Span, responseInfo)
                ?? throw new PoolCallException(PoolCallCodes.MalformedResponse, "The response payload is empty.");
        }
        catch (JsonException)
        {
            throw new PoolCallException(PoolCallCodes.MalformedResponse, "The response payload does not fit the expected type.");
        }
    }

    private bool Send(LinkHeader header, ReadOnlyMemory<byte> payload)
    {
        if (ended.IsCancellationRequested)
        {
            return false;
        }

        var frame = new LinkFrame(header, payload).ToBytes();
        if (Interlocked.Add(ref pendingBytes, frame.Length) > LinkFrame.MaxBytes)
        {
            Dispose();
            LogNotReading(logger, LinkFrame.MaxBytes);
            return false;
        }

        return outgoing.Writer.TryWrite(frame);
    }

    private async Task WriteFramesAsync()
    {
        try
        {
            await foreach (var frame in outgoing.Reader.ReadAllAsync(ended.Token).ConfigureAwait(false))
            {
                await stream.WriteAsync(frame, ended.Token).ConfigureAwait(false);
                Interlocked.Add(ref pendingBytes, -frame.Length);
            }
        }
        catch (Exception exception) when (IsEnd(exception))
        {
        }

        Dispose();
    }

    private async Task ReadFramesAsync()
    {
        try
        {
            while (true)
            {
                Take(await LinkFrame.ReadAsync(stream, limits, ended.Token).ConfigureAwait(false));
            }
        }
        catch (Exception exception) when (IsEnd(exception))
        {
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException)
        {
            LogMalformed(logger, exception);
        }
    }

    private static bool IsEnd(Exception exception) =>
        exception is IOException or OperationCanceledException or SocketException or ObjectDisposedException;

    private void Take(LinkFrame frame)
    {
        var header = frame.Header;
        switch (header.Kind)
        {
            case LinkFrameKind.Call:
                Serve(header, frame.Payload);
                break;
            case LinkFrameKind.Post:
                Receive(header, frame.Payload);
                break;
            case LinkFrameKind.Cancel:
                if (serving.TryGetValue(header.Id, out var call))
                {
                    call.Cancel();
                }

                break;
            case LinkFrameKind.Ok:
                Settle(header.Id, new EnvelopeOutcome.Ok(frame.Payload));
                break;
            case LinkFrameKind.Failed:
                Settle(header.Id, EnvelopeOutcome.Failed.Of(PoolCallException.Cut(header.Code ?? PoolCallCodes.MalformedResponse, header.Message ?? string.Empty, header.Data)));
                break;
            default:
                throw new InvalidDataException($"A frame of the link has the unknown kind {header.Kind}.");
        }
    }

    private static PoolRequestContext ContextOf(LinkHeader header) =>
        new(header.Target ?? throw new InvalidDataException("A frame of the link names no target."), header.Meta ?? NoMeta);

    private void Settle(long id, EnvelopeOutcome outcome)
    {
        if (waiting.TryGetValue(id, out var answer))
        {
            answer.TrySetResult(outcome);
        }
    }

    private void Receive(LinkHeader header, ReadOnlyMemory<byte> payload)
    {
        try
        {
            receiver.Post(ContextOf(header), payload);
        }
        catch (Exception exception) when (exception is not InvalidDataException)
        {
            LogPostFailed(logger, exception, header.Target);
        }
    }

    private void Serve(LinkHeader header, ReadOnlyMemory<byte> payload)
    {
        var call = new LinkCall(ContextOf(header), payload, header.Options?.ToCallOptions() ?? default);
        var withinCalls = Interlocked.Increment(ref served) <= limits.Calls;
        var withinBytes = Interlocked.Add(ref servedBytes, payload.Length) <= limits.CallBytes;
        if (withinCalls && withinBytes)
        {
            _ = ServeAsync(header.Id, call);
        }
        else
        {
            Release(payload);
            Send(new LinkHeader(LinkFrameKind.Failed, header.Id, Code: PoolCallCodes.Busy, Message: "Too many calls of the plugin wait for an answer."), default);
        }
    }

    private void Release(ReadOnlyMemory<byte> payload)
    {
        Interlocked.Add(ref servedBytes, -payload.Length);
        Interlocked.Decrement(ref served);
    }

    private async Task ServeAsync(long id, LinkCall call)
    {
        var cancelled = new CancellationTokenSource();
        serving[id] = cancelled;
        if (ended.IsCancellationRequested)
        {
            await cancelled.CancelAsync().ConfigureAwait(false);
        }

        try
        {
            var outcome = await AnswerAsync(call, cancelled.Token).ConfigureAwait(false);
            if (outcome is EnvelopeOutcome.Ok ok)
            {
                Send(new LinkHeader(LinkFrameKind.Ok, id), ok.Payload);
            }
            else if (outcome is EnvelopeOutcome.Failed failed)
            {
                Send(new LinkHeader(LinkFrameKind.Failed, id, Code: failed.Code, Message: failed.Message, Data: failed.Data), default);
            }
        }
        catch (OperationCanceledException) when (cancelled.IsCancellationRequested)
        {
        }
        finally
        {
            serving.TryRemove(id, out _);
        }
    }

    private async Task<EnvelopeOutcome> AnswerAsync(LinkCall call, CancellationToken cancellationToken)
    {
        try
        {
            return await OutcomeAsync(call, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Release(call.Payload);
        }
    }

    private async Task<EnvelopeOutcome> OutcomeAsync(LinkCall call, CancellationToken cancellationToken)
    {
        try
        {
            return await receiver.CallAsync(call, cancellationToken).ConfigureAwait(false);
        }
        catch (PoolCallException exception)
        {
            return EnvelopeOutcome.Failed.Of(exception);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogCallFailed(logger, exception, call.Context.Target);
            return EnvelopeOutcome.Failed.Of(PoolCallCodes.HandlerFailed, "The handler failed.");
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The other side of the link does not read; more than {MaxBytes} bytes were waiting, so the link was ended.")]
    private static partial void LogNotReading(ILogger logger, int maxBytes);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The link was ended because the other side sent a frame that cannot be read.")]
    private static partial void LogMalformed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "A message for {Target} on the link failed.")]
    private static partial void LogPostFailed(ILogger logger, Exception exception, string? target);

    [LoggerMessage(Level = LogLevel.Error, Message = "A call of {Target} on the link failed.")]
    private static partial void LogCallFailed(ILogger logger, Exception exception, string target);
}
