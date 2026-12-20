using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Reeve.PluginHost.Protocol.Session;

public sealed partial class EnvelopeDispatcher(PoolHandlerRegistry handlers, TimeProvider clock, ILogger logger, int maxConcurrent = int.MaxValue, string busyMessage = "This process is handling too many requests.", string namesFullMessage = "Too many processes are calling this process at once.", int maxNames = InboundSlots.MaxCallerNames)
{
    private const string HandlerFailedMessage = "The handler failed.";

    private readonly InboundSlots slots = new(maxConcurrent, maxNames);
    private int namesFullLogged;

    public int TrackedCallers => slots.Tracked;

    public int InFlightOf(string? caller) => slots.InFlight(caller);

    public async Task<EnvelopeOutcome> RunAsync(PoolRequestContext context, ReadOnlyMemory<byte> payload, TimeSpan? deadline, CancellationToken cancellationToken)
    {
        if (payload.Length > PoolPayloadLimits.MaxEnvelopeBytes)
        {
            return EnvelopeOutcome.Failed.Of(PoolCallCodes.RequestTooLarge, $"The request does not fit into one call of {PoolPayloadLimits.MaxEnvelopeBytes} bytes.");
        }

        if (!handlers.TryFind(context.Target, out var handler))
        {
            return EnvelopeOutcome.Failed.Of(PoolCallCodes.TargetUnknown, $"No handler is registered for '{context.Target}'.");
        }

        switch (slots.Enter(context.Meta.GetValueOrDefault(PoolRequestMeta.Caller)))
        {
            case InboundSlots.InboundAdmission.Taken taken:
                using (taken)
                {
                    return await RunLimitedAsync(handler, context, payload, deadline, cancellationToken).ConfigureAwait(false);
                }

            case InboundSlots.InboundAdmission.Full:
                return EnvelopeOutcome.Failed.Of(PoolCallCodes.Busy, busyMessage);

            case InboundSlots.InboundAdmission.NamesFull:
                if (Interlocked.Exchange(ref namesFullLogged, 1) == 0)
                {
                    LogNamesFull(logger, maxNames);
                }

                return EnvelopeOutcome.Failed.Of(PoolCallCodes.Busy, namesFullMessage);

            default:
                throw new InvalidOperationException("The inbound admission is not a known case.");
        }
    }

    private async Task<EnvelopeOutcome> RunLimitedAsync(PoolRequestHandler handler, PoolRequestContext context, ReadOnlyMemory<byte> payload, TimeSpan? deadline, CancellationToken cancellationToken)
    {
        if (deadline is { } limit && limit <= TimeSpan.Zero)
        {
            return DeadlineExceeded();
        }

        if (!TryRead(payload, out var element))
        {
            return EnvelopeOutcome.Failed.Of(PoolCallCodes.MalformedRequest, "The request payload is not JSON.");
        }

        using var expiry = deadline is { } span ? new CancellationTokenSource(span, clock) : new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, expiry.Token);
        var outcome = await RunHandlerAsync(handler, context, element, linked.Token).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return expiry.IsCancellationRequested ? DeadlineExceeded() : outcome;
    }

    private static bool TryRead(ReadOnlyMemory<byte> payload, out JsonElement element)
    {
        try
        {
            element = PoolPayload.Element(payload);
            return true;
        }
        catch (JsonException)
        {
            element = default;
            return false;
        }
    }

    private static EnvelopeOutcome DeadlineExceeded() =>
        EnvelopeOutcome.Failed.Of(PoolCallCodes.DeadlineExceeded, "The request exceeded its deadline.");

    private static EnvelopeOutcome Answer(JsonElement result)
    {
        var bytes = PoolPayload.Bytes(result);
        return bytes.Length > PoolPayloadLimits.MaxEnvelopeBytes
            ? EnvelopeOutcome.Failed.Of(PoolCallCodes.ResponseTooLarge, $"The response does not fit into one call of {PoolPayloadLimits.MaxEnvelopeBytes} bytes.")
            : new EnvelopeOutcome.Ok(bytes);
    }

    private async Task<EnvelopeOutcome> RunHandlerAsync(PoolRequestHandler handler, PoolRequestContext context, JsonElement element, CancellationToken cancellationToken)
    {
        try
        {
            return Answer(await handler(context, element, cancellationToken).ConfigureAwait(false));
        }
        catch (PoolCallException exception)
        {
            return EnvelopeOutcome.Failed.Of(exception);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogHandlerFailed(logger, exception, context.Target);
            return EnvelopeOutcome.Failed.Of(PoolCallCodes.HandlerFailed, HandlerFailedMessage);
        }
        catch (Exception)
        {
            return DeadlineExceeded();
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Calls arrive under more than {MaxNames} distinct caller names; calls under a further name are answered busy until the calls of a caller that is gone have ended.")]
    private static partial void LogNamesFull(ILogger logger, int maxNames);

    [LoggerMessage(Level = LogLevel.Error, Message = "The handler for pool target {Target} failed.")]
    private static partial void LogHandlerFailed(ILogger logger, Exception exception, string target);
}
