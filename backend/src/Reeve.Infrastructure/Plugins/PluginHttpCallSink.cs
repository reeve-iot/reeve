using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

public sealed partial class PluginHttpCallSink : IHttpCallSink
{
    public const string PluginHostNotAllowlistedReason = "PluginHostNotAllowlisted";

    private const string Subsystem = "plugin";

    private readonly ILogger _logger;
    private readonly string? _pluginTypeId;
    private readonly Guid? _instanceId;
    private readonly string _alertSubject;
    private readonly IBlockedEgressRecorder? _blockedEgress;
    private readonly OpenEgressAlerts _openAlerts;

    public PluginHttpCallSink(
        ILogger logger,
        OpenEgressAlerts openAlerts,
        string? pluginTypeId = null,
        Guid? instanceId = null,
        IBlockedEgressRecorder? blockedEgress = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _openAlerts = openAlerts ?? throw new ArgumentNullException(nameof(openAlerts));
        _pluginTypeId = pluginTypeId;
        _instanceId = instanceId;
        _alertSubject = EgressAlertSubject.Of(Subsystem, pluginTypeId, instanceId);
        _blockedEgress = blockedEgress;
    }

    public void Record(HttpCallRecord call)
    {
        if (call.Error is null && call.StatusCode is int status)
        {
            LogPluginHttpCall(_logger, call.Method, call.Host, call.Path, status, call.DurationMs);
            _openAlerts.CallAllowed(_alertSubject, _instanceId, call.Host, call.Port);
            return;
        }

        _logger.LogWarning("Plugin HTTP {Method} {Host}{Path} failed ({Error}) after {DurationMs}ms",
            call.Method, call.Host, call.Path, call.Error, call.DurationMs);

        var isEgressDenial = string.Equals(call.Error, nameof(PluginEgressNotAllowedException), StringComparison.Ordinal);
        if (_blockedEgress is not null)
        {
            if (string.Equals(call.Error, nameof(SsrfBlockedException), StringComparison.Ordinal))
                RecordBlocked(call.Host, call.BlockReason ?? nameof(SsrfBlockedException), call.ResolvedIp, call.BlockedPort);
            else if (isEgressDenial)
                RecordBlocked(call.Host, PluginHostNotAllowlistedReason, port: call.Port);
        }
    }

    private void RecordBlocked(string host, string reason, string? resolvedIp = null, int? port = null) =>
        _blockedEgress!.Record(new BlockedEgressSignal(
            Host: host, Port: port, Scheme: null, ResolvedIp: resolvedIp,
            Reason: reason, Subsystem: Subsystem,
            PluginTypeId: _pluginTypeId, PluginInstanceId: _instanceId,
            WorkflowExecutionId: null, ActorUserId: null));

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin HTTP {Method} {Host}{Path} -> {Status} in {DurationMs}ms")]
    private static partial void LogPluginHttpCall(ILogger logger, string method, string host, string path, int status, long durationMs);
}
