using Reeve.PluginAbstractions.Repairs;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Facade;

internal sealed class PoolIssueRegistry(Guid instanceId, IPoolCaller host) : IPluginIssueRegistry
{
    public async Task RaiseIssueAsync(
        string code,
        IssueSeverity severity,
        string message,
        string? fixHint = null,
        string? repairFlowId = null,
        IReadOnlyDictionary<string, object?>? metadata = null,
        CancellationToken cancellationToken = default) =>
        await RaiseAsync(
            new RaiseIssueRequest(instanceId, code, severity, message, fixHint, repairFlowId, PluginValues.ToElements(metadata), null, null),
            cancellationToken).ConfigureAwait(false);

    public async Task RaiseIssueAsync(IssueReport report, CancellationToken cancellationToken) =>
        await RaiseAsync(
            new RaiseIssueRequest(
                instanceId,
                report.Code,
                report.Severity,
                report.Message,
                report.FixHint,
                report.RepairFlowId,
                PluginValues.ToElements(report.Metadata),
                report.Subject,
                report.DocsUrl),
            cancellationToken).ConfigureAwait(false);

    public Task ClearIssueAsync(string code, CancellationToken cancellationToken = default) =>
        ClearAsync(code, null, cancellationToken);

    public Task ClearIssueAsync(string code, string? subject, CancellationToken cancellationToken) =>
        ClearAsync(code, subject, cancellationToken);

    private Task RaiseAsync(RaiseIssueRequest request, CancellationToken cancellationToken) =>
        host.CallAsync(
            HostTargets.RaiseIssue,
            request,
            PoolPluginJson.Default.RaiseIssueRequest,
            PoolProtocolJson.Default.PoolEmpty,
            PoolHostServices.OptionsFor(instanceId),
            cancellationToken);

    private Task ClearAsync(string code, string? subject, CancellationToken cancellationToken) =>
        host.CallAsync(
            HostTargets.ClearIssue,
            new ClearIssueRequest(instanceId, code, subject),
            PoolPluginJson.Default.ClearIssueRequest,
            PoolProtocolJson.Default.PoolEmpty,
            PoolHostServices.OptionsFor(instanceId),
            cancellationToken);
}
