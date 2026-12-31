using Reeve.Contracts;

namespace Reeve.Mobile.Core.Devices;

public sealed record DeviceSheetHeader(
    string Name,
    Guid? RoomId,
    string? RoomName,
    DeviceCategory Category,
    string IconKey,
    TileTone Tone,
    string StatusLine,
    bool IsOffline,
    bool ViewOnly)
{
    private const string ClauseSeparator = " · ";

    public string Subtitle => string.Join(
        ClauseSeparator,
        new[] { RoomName, StatusLine, ViewOnly ? "View only" : null }.Where(clause => !string.IsNullOrWhiteSpace(clause)));

    public TileTone OnTone => Category == DeviceCategory.Light ? TileTone.Warn : TileTone.Ok;

    public bool HasRoom => RoomId is not null && !string.IsNullOrWhiteSpace(RoomName);

    public string RoomValue => HasRoom ? RoomName! : "Not in a room";

    public string RestOfRoomText => HasRoom ? $"Rest of {RoomName}" : string.Empty;

    public static DeviceSheetHeader From(TypedDeviceDetailResponse detail, DateTimeOffset nowUtc, bool silent = false)
    {
        ArgumentNullException.ThrowIfNull(detail);
        var tile = DeviceTileState.From(detail.ToSummary(silent), nowUtc, honoursReadingChoice: false);
        return new DeviceSheetHeader(
            detail.FriendlyName,
            detail.RoomId,
            detail.RoomName,
            tile.Category,
            tile.IconKey,
            tile.Tone,
            tile.StatusLine,
            tile.IsOffline,
            ViewOnly: !detail.EffectiveAccess.CanControl);
    }
}
