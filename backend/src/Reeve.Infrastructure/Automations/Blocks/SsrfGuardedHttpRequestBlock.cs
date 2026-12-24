using Microsoft.Extensions.DependencyInjection;
using Reeve.Egress;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Security;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Blocks;

namespace Reeve.Infrastructure.Automations.Blocks;

public sealed class SsrfGuardedHttpRequestBlock : HttpRequestBlock
{
    private const string Subsystem = "core:workflow-http";

    protected override HttpClientLease ResolveHttpClient(WorkflowBlockContext context)
    {
        var httpClientFactory = context.Services.GetRequiredService<IHttpClientFactory>();
        var recorder = context.Services.GetService<IWorkflowHttpCallRecorder>();
        if (recorder is null)
            return new HttpClientLease(httpClientFactory.CreateClient("workflow-http-request"), CallerOwnsClient: false);

        var sink = new WorkflowHttpCallSink(
            recorder, nodeId: context.NodeId ?? "HttpRequest", blockTypeId: "HttpRequest",
            openAlerts: context.Services.GetRequiredService<OpenEgressAlerts>(),
            blockedEgress: context.Services.GetService<IBlockedEgressRecorder>(), subsystem: Subsystem,
            workflowExecutionId: context.ExecutionId, actorUserId: context.UserId);
        var logging = new LoggingHttpHandler(sink, HttpCallPathPolicy.Verbatim, recordUnanswered: true)
        { InnerHandler = new ClientBridgeHandler(httpClientFactory.CreateClient("workflow-http-request")) };
        return new HttpClientLease(new HttpClient(logging), CallerOwnsClient: true);
    }

    protected override void ValidateUrl(string url, WorkflowBlockContext context)
    {
        try
        {
            context.Services.GetRequiredService<SsrfGuard>().ValidateUrl(url);
        }
        catch (SsrfBlockedException ex)
        {
            context.Services.GetService<IBlockedEgressRecorder>()?.Record(new BlockedEgressSignal(
                Host: ex.Host,
                Port: ex.Port,
                Scheme: Uri.TryCreate(url, UriKind.Absolute, out var blockedUri) ? blockedUri.Scheme : null,
                ResolvedIp: ex.ResolvedIp?.ToString(),
                Reason: ex.Reason.ToString(),
                Subsystem: Subsystem,
                PluginTypeId: null,
                PluginInstanceId: null,
                WorkflowExecutionId: context.ExecutionId,
                ActorUserId: context.UserId));
            throw;
        }
    }

    protected override bool IsEgressBlocked(Exception exception) =>
        exception is SsrfBlockedException || base.IsEgressBlocked(exception);
}

public sealed class SsrfGuardedHttpRequestBlockFactory : HttpRequestBlockFactory
{
    public override IWorkflowBlockPlugin Create() => new SsrfGuardedHttpRequestBlock();
}
