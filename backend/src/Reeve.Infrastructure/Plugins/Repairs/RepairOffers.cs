namespace Reeve.Infrastructure.Plugins.Repairs;

public static class RepairOffers
{
    public static string? Offered(Guid? pluginInstanceId, string? repairFlowId, IPluginInstanceManager plugins) =>
        pluginInstanceId is { } instanceId && plugins.IsSupervised(instanceId) ? null : repairFlowId;
}
