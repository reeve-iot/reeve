using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Security;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginEgressGate(
    PluginConnectPolicy connectPolicy,
    string pluginTypeId,
    Guid subjectId,
    bool subjectIsPluginInstance,
    ILogger logger,
    OpenEgressAlerts openAlerts,
    IBlockedEgressRecorder? blockedEgress,
    long maxResponseContentBufferBytes)
{
    private const string Subsystem = "plugin";

    private readonly Guid? _pluginInstanceId = subjectIsPluginInstance ? subjectId : null;

    private readonly string _alertSubject = EgressAlertSubject.Of(Subsystem, pluginTypeId, subjectIsPluginInstance ? subjectId : null);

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
            PluginTypeId: pluginTypeId, PluginInstanceId: _pluginInstanceId,
            WorkflowExecutionId: null, ActorUserId: null));
    }

    public void AddressRefused(SsrfBlockedException blocked) =>
        Record(new BlockedEgressSignal(
            Host: blocked.Host.ToLowerInvariant(), Port: blocked.Port, Scheme: null, ResolvedIp: blocked.ResolvedIp?.ToString(),
            Reason: blocked.Reason.ToString(), Subsystem: Subsystem,
            PluginTypeId: pluginTypeId, PluginInstanceId: _pluginInstanceId,
            WorkflowExecutionId: null, ActorUserId: null));

    public void Connected(string host, int port) => openAlerts.CallAllowed(_alertSubject, _pluginInstanceId, host, port);

    public void ConnectionClosed(string host, int port, TimeSpan duration, long bytesSent, long bytesReceived) =>
        logger.LogInformation(
            "Plugin connection {Host}:{Port} closed after {DurationMs}ms, {BytesSent} bytes sent, {BytesReceived} bytes received",
            host.ToLowerInvariant(), port, (long)duration.TotalMilliseconds, bytesSent, bytesReceived);

    private void Record(BlockedEgressSignal signal) => blockedEgress?.Record(signal);
}
