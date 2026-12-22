using Reeve.Application.Auditing;

namespace Reeve.Application.Plugins.ConfigFlow;

public static class ConfigFlowAudit
{
    public static AuditEntry End(Guid userId, string outcome, ConfigFlowState state, object metadata) =>
        state.IsActionFlow
            ? new AuditEntry(userId, $"pluginactionflow.{outcome}", "PluginInstance", state.ActionFlowInstanceId, metadata)
            : new AuditEntry(userId, $"plugin.configflow.{outcome}", "ConfigFlow", null, metadata);
}
