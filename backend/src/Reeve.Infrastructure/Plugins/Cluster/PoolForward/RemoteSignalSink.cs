using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal sealed partial class RemoteSignalSink(
    IReplicaRequestRelay relay,
    ReplicaProcess forwarder,
    Guid sessionId,
    Action<Guid, bool> ended,
    ILogger logger) : ICameraSignalSink
{
    private long sequence;
    private int over;

    public async ValueTask RaiseAsync(CameraSignal signal, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref over) != 0)
        {
            return;
        }

        var delivered = await DeliveredAsync(signal, cancellationToken).ConfigureAwait(false) == Delivery.Accepted;
        if (!delivered || signal.Kind == CameraSignalKind.End)
        {
            End(notifyForwarder: !delivered && signal.Kind != CameraSignalKind.End);
        }
    }

    public async Task SendEndAsync()
    {
        if (await DeliveredAsync(new CameraSignal(CameraSignalKind.End, EndReason: CameraEndReason.Unknown), CancellationToken.None).ConfigureAwait(false) == Delivery.NotAnswered)
        {
            LogEndNotSent(logger, sessionId);
        }
    }

    public void End(bool notifyForwarder)
    {
        if (Interlocked.Exchange(ref over, 1) == 0)
        {
            ended(sessionId, notifyForwarder);
        }
    }

    public bool MarkOver() => Interlocked.Exchange(ref over, 1) == 0;

    private enum Delivery
    {
        Accepted,
        Refused,
        NotAnswered,
    }

    private async Task<Delivery> DeliveredAsync(CameraSignal signal, CancellationToken cancellationToken)
    {
        try
        {
            var payload = PoolCallbackWire.WriteRequest(new PoolCallbackRequest(
                PoolBuild.Current,
                forwarder.ProcessId,
                sessionId,
                Interlocked.Increment(ref sequence),
                JsonSerializer.SerializeToElement(CameraWireMapping.ToWire(signal), PoolPluginJson.Default.SignalWire)));
            if (relay.RequestSize(PoolCallbackWire.Kind, payload, processAddressed: true) > relay.MaxPayloadBytes)
            {
                LogTooLarge(logger, sessionId);
                return Delivery.NotAnswered;
            }

            var outcome = await relay.SendWithoutRosterAsync(
                forwarder, PoolCallbackWire.Kind, payload, PoolCallbackBudget.CallbackAnswerBudget, PoolCallbackBudget.Take, cancellationToken).ConfigureAwait(false);
            return outcome is ReplicaRelayOutcome.Answered answered ? (Accepted(answered.Reply) ? Delivery.Accepted : Delivery.Refused) : Delivery.NotAnswered;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            LogSendFailed(logger, exception, sessionId);
            return Delivery.NotAnswered;
        }
    }

    private static bool Accepted(string reply)
    {
        try
        {
            return PoolCallbackWire.ReadAnswer(reply).Status == PoolCallbackStatus.Ok;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A signal of the WebRTC session {SessionId:N} does not fit the relay; the session ends.")]
    private static partial void LogTooLarge(ILogger logger, Guid sessionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A signal of the WebRTC session {SessionId:N} could not be sent to the replica that holds its viewer; the session ends.")]
    private static partial void LogSendFailed(ILogger logger, Exception exception, Guid sessionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The replica that holds the viewer of the WebRTC session {SessionId:N} could not be sent the end of the session; the viewer learns of it at its next signal or when its replica sees another host for the pool.")]
    private static partial void LogEndNotSent(ILogger logger, Guid sessionId);
}
