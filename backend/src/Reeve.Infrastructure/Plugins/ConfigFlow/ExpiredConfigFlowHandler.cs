using Reeve.Application.Auditing;
using Reeve.Application.Plugins.ConfigFlow;
using Reeve.Infrastructure.Dialogs;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Infrastructure.Plugins.ConfigFlow;

internal sealed class ExpiredConfigFlowHandler(ConfigFlowEndHook endHook, IAuditWriter auditWriter) : IExpiredDialogHandler
{
    public string Kind => ConfigFlowOrchestrator.DialogKind;

    public async Task HandleAsync(string dialogId, string stateJson, CancellationToken cancellationToken)
    {
        var flow = ConfigFlowOrchestrator.Read(stateJson);
        endHook.Tell(flow, ConfigFlowEndReason.Expired);
        await auditWriter.WriteAsync(
            ConfigFlowAudit.End(flow.UserId, "expired", flow, flow.IsActionFlow
                ? new { flowId = flow.FlowId, pluginTypeId = flow.PluginTypeId, actionId = flow.ActionId }
                : new { flowId = flow.FlowId }),
            cancellationToken);
    }
}
