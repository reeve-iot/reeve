namespace Reeve.Infrastructure.Plugins.Repairs;

public static class RepairOffers
{
    public static string? Offered(Guid? pluginInstanceId, string? repairFlowId, Func<IPluginInstanceManager> plugins) =>
        (pluginInstanceId, repairFlowId) switch
        {
            (_, null) => null,
            ({ } instanceId, _) when plugins().IsSupervised(instanceId) => null,
            _ => repairFlowId,
        };
}
