using Reeve.Domain.Entities;
using Reeve.Infrastructure.Security;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Plugins;

public sealed class WorkflowHttpCallSink : IHttpCallSink
{
    private readonly IWorkflowHttpCallRecorder _recorder;
    private readonly string _nodeId;
    private readonly string _blockTypeId;
    private readonly IBlockedEgressRecorder? _blockedEgress;
    private readonly string _subsystem;
    private readonly Guid? _workflowExecutionId;
    private readonly Guid? _actorUserId;
    private readonly OpenEgressAlerts _openAlerts;

    public WorkflowHttpCallSink(
        IWorkflowHttpCallRecorder recorder,
        string nodeId,
        string blockTypeId,
        OpenEgressAlerts openAlerts,
        IBlockedEgressRecorder? blockedEgress = null,
        string subsystem = "core:workflow-http",
        Guid? workflowExecutionId = null,
        Guid? actorUserId = null)
    {
        _openAlerts = openAlerts ?? throw new ArgumentNullException(nameof(openAlerts));
        _recorder = recorder ?? throw new ArgumentNullException(nameof(recorder));
        _nodeId = nodeId ?? throw new ArgumentNullException(nameof(nodeId));
        _blockTypeId = blockTypeId ?? throw new ArgumentNullException(nameof(blockTypeId));
        _blockedEgress = blockedEgress;
        _subsystem = subsystem ?? throw new ArgumentNullException(nameof(subsystem));
        _workflowExecutionId = workflowExecutionId;
        _actorUserId = actorUserId;
    }

    public void Record(HttpCallRecord call)
    {
        var status = call.StatusCode is int s ? s.ToString() : (call.Error ?? "error");
        var message = $"HTTP {call.Method} {call.Host}{call.Path} -> {status} in {call.DurationMs}ms";
        var dataJson =
            $"{{\"method\":\"{call.Method}\",\"host\":\"{call.Host}\",\"path\":\"{JsonEscape(call.Path)}\"," +
            $"\"status\":{(call.StatusCode is int sc ? sc.ToString() : "null")},\"durationMs\":{call.DurationMs}}}";
        _recorder.Append(new RecordedHttpCall(_nodeId, _blockTypeId, message, dataJson,
            call.Error is not null ? LogEntryLevel.Warning : LogEntryLevel.Info));

        if (call.StatusCode is not null) _openAlerts.CallAllowed(_subsystem, null, call.Host, call.Port);

        if (_blockedEgress is not null &&
            string.Equals(call.Error, nameof(SsrfBlockedException), StringComparison.Ordinal))
        {
            _blockedEgress.Record(new BlockedEgressSignal(
                Host: call.Host, Port: call.BlockedPort, Scheme: null, ResolvedIp: call.ResolvedIp,
                Reason: call.BlockReason ?? nameof(SsrfBlockedException), Subsystem: _subsystem,
                PluginTypeId: null, PluginInstanceId: null,
                WorkflowExecutionId: _workflowExecutionId, ActorUserId: _actorUserId));
        }
    }

    private static string JsonEscape(string s) =>
        s.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
}
