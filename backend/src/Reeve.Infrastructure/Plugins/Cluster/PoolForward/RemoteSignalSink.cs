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
    Action<Guid> ended,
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

        if (!await DeliveredAsync(signal, cancellationToken).ConfigureAwait(false) || signal.Kind == CameraSignalKind.End)
        {
            End();
        }
    }

    public void End()
    {
        if (Interlocked.Exchange(ref over, 1) == 0)
        {
            ended(sessionId);
        }
    }

    private async Task<bool> DeliveredAsync(CameraSignal signal, CancellationToken cancellationToken)
    {
        var payload = PoolCallbackWire.WriteRequest(new PoolCallbackRequest(
            PoolBuild.Current,
            forwarder.ProcessId,
            sessionId,
            ++sequence,
            JsonSerializer.SerializeToElement(CameraWireMapping.ToWire(signal), PoolPluginJson.Default.SignalWire)));
        if (relay.RequestSize(PoolCallbackWire.Kind, payload, processAddressed: true) > relay.MaxPayloadBytes)
        {
            LogTooLarge(logger, sessionId);
            return false;
        }

        try
        {
            var outcome = await relay.SendWithoutRosterAsync(
                forwarder, PoolCallbackWire.Kind, payload, PoolCallbackBudget.CallbackAnswerBudget, PoolCallbackBudget.Take, cancellationToken).ConfigureAwait(false);
            return outcome is ReplicaRelayOutcome.Answered answered && Accepted(answered.Reply);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            LogSendFailed(logger, exception, sessionId);
            return false;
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
}
