namespace Reeve.Application.Devices.ModelFindings;

public static class RetiredDeviceReferences
{
    public static bool Keeps(DeviceReference reference) => reference.Kind != DeviceReferenceKind.ChannelLabel;
}
