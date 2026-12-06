using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Security;

namespace Reeve.Infrastructure.Plugins;

internal sealed partial class PluginEgressGate(
    PluginConnectPolicy connectPolicy,
    string pluginTypeId,
    Guid subjectId,
    Guid? pluginInstanceId,
    ILogger logger,
    OpenEgressAlerts openAlerts,
    IBlockedEgressRecorder? blockedEgress,
    long maxResponseContentBufferBytes)
{
    private const string Subsystem = "plugin";

    private readonly string _alertSubject = EgressAlertSubject.Of(Subsystem, pluginTypeId, pluginInstanceId);

    internal static string TlsSubsystemOf(string pluginTypeId, Guid instanceId) => $"plugin:{pluginTypeId}:{instanceId:N}";

    public PluginConnectPolicy ConnectPolicy { get; } = connectPolicy;

    public string PoolTlsSubsystem { get; } = $"{TlsSubsystemOf(pluginTypeId, subjectId)}:pool";

    public long MaxResponseContentBufferBytes { get; } = maxResponseContentBufferBytes;

    public bool Admits(string host, int port) => ConnectPolicy.Scope.Admits(host, port);

    public void HostRefused(string host, int port)
    {
        var normalized = host.ToLowerInvariant();
        logger.LogWarning(PluginEgressAllowlistHandler.DeniedMessage, pluginTypeId, normalized);
        Record(new BlockedEgressSignal(
            Host: normalized, Port: port, Scheme: null, ResolvedIp: null,
            Reason: PluginHttpCallSink.PluginHostNotAllowlistedReason, Subsystem: Subsystem,
            PluginTypeId: pluginTypeId, PluginInstanceId: pluginInstanceId,
            WorkflowExecutionId: null, ActorUserId: null));
    }

    public void AddressRefused(SsrfBlockedException blocked) =>
        Record(new BlockedEgressSignal(
            Host: blocked.Host.ToLowerInvariant(), Port: blocked.Port, Scheme: null, ResolvedIp: blocked.ResolvedIp?.ToString(),
            Reason: blocked.Reason.ToString(), Subsystem: Subsystem,
            PluginTypeId: pluginTypeId, PluginInstanceId: pluginInstanceId,
            WorkflowExecutionId: null, ActorUserId: null));

    public void Connected(string host, int port) => openAlerts.CallAllowed(_alertSubject, pluginInstanceId, host, port);

    public void ConnectionClosed(string host, int port, TimeSpan duration, long bytesSent, long bytesReceived)
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            var loggedHost = host.ToLowerInvariant();
            var durationMs = (long)duration.TotalMilliseconds;
            LogPluginConnectionClosedAfterMs(logger, loggedHost, port, durationMs, bytesSent, bytesReceived);
        }
    }

    private void Record(BlockedEgressSignal signal) => blockedEgress?.Record(signal);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin connection {Host}:{Port} closed after {DurationMs}ms, {BytesSent} bytes sent, {BytesReceived} bytes received")]
    private static partial void LogPluginConnectionClosedAfterMs(ILogger logger, string host, int port, long durationMs, long bytesSent, long bytesReceived);
}
