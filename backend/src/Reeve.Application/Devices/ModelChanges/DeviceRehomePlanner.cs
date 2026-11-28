namespace Reeve.Application.Devices.ModelChanges;

public enum DeviceRehomeAction { None, AssignInPlace, RehomeToNew, ReturnTo }

public sealed record DeviceRehomePlan(DeviceRehomeAction Action, bool RetireOwner);

public static class DeviceRehomePlanner
{
    public static DeviceRehomePlan Plan(global::Reeve.Contracts.Devices.Canonical.DeviceType logicalType,
        global::Reeve.Contracts.Devices.Canonical.DeviceType reportedType, int sourceCount, bool hasReturnTarget)
    {
        if (sourceCount < 1) throw new ArgumentOutOfRangeException(nameof(sourceCount));
        if (reportedType == global::Reeve.Contracts.Devices.Canonical.DeviceType.Unknown || logicalType == reportedType)
            return new(DeviceRehomeAction.None, false);
        if (logicalType == global::Reeve.Contracts.Devices.Canonical.DeviceType.Unknown)
            return new(DeviceRehomeAction.AssignInPlace, false);
        return new(hasReturnTarget ? DeviceRehomeAction.ReturnTo : DeviceRehomeAction.RehomeToNew, sourceCount == 1);
    }
}
