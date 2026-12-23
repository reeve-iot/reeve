namespace Reeve.PluginHost.Native;

internal static class OperationGroups
{
    public static IReadOnlyList<OperationGroup> All { get; } =
    [
        new CoreOperations(),
        new DeviceReportOperations(),
        new HttpOperations(),
        new CameraOperations(),
        new BlockOperations(),
        new AlertOperations(),
        new ScriptOperations(),
        new FlowOperations(),
        new PanelOperations(),
        new PeerOperations(),
        new DeviceOperations(),
        new StorageOperations(),
        new ServiceOperations(),
        new OutputOperations(),
        new ConnectionOperations(),
        new EgressOperations(),
        new MetricOperations(),
    ];
}
