namespace Reeve.PluginAbstractions.Repairs;

/// <summary>Optional interface for plugins that publish repair flows, indexed by <see cref="IRepairFlow.RepairFlowId"/>
/// at load time. Plugins that omit it can still raise issues — operators just see no "Fix" button.</summary>
public interface IRepairFlowFactory
{
    /// <summary>The repair flows this plugin publishes; evaluated once at registration, so it must be
    /// deterministic. Each <see cref="IRepairFlow.RepairFlowId"/> must be unique within the plugin.</summary>
    IReadOnlyCollection<IRepairFlow> RepairFlows { get; }
}
