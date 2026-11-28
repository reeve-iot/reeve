namespace Reeve.Mobile.Core.Navigation;

public sealed class DeviceSheetTarget
{
    public int? PendingChannelIndex { get; set; }

    public void Clear() => PendingChannelIndex = null;
}
