using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Automations;

public static class ReevePorts
{
    public static readonly PortValueType Device = PortValueType.Of("Device");
    public static readonly PortValueType Room = PortValueType.Of("Room");
    public static readonly PortValueType Scene = PortValueType.Of("Scene");

    public static readonly PortValueType Devices = PortValueType.CollectionOf(Device);
    public static readonly PortValueType Rooms = PortValueType.CollectionOf(Room);
}
