namespace Reeve.Mobile.Core.Navigation;

public sealed class DevicesFilterState
{
    public Guid? PendingRoomId { get; set; }

    public void Clear() => PendingRoomId = null;
}
