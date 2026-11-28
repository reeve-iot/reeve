using Reeve.Application.Auditing;

namespace Reeve.Application.Plugins.ConfigFlow;

public static class ConfigFlowAudit
{
    public static AuditEntry End(Guid userId, string outcome, bool isActionFlow, Guid? actionInstanceId, object metadata) =>
        isActionFlow
            ? new AuditEntry(userId, $"pluginactionflow.{outcome}", "PluginInstance", actionInstanceId, metadata)
            : new AuditEntry(userId, $"plugin.configflow.{outcome}", "ConfigFlow", null, metadata);

    public static AuditEntry End(Guid userId, string outcome, ConfigFlowState state, object metadata) =>
        End(userId, outcome, state.IsActionFlow, state.ActionFlowInstanceId, metadata);
}
