using System.Text.Json.Serialization;

namespace Reeve.Infrastructure.ObjectStorage.Migration;

internal sealed record PrepareStorageSwitch(Guid SwitchId, string? Folder, string? MarkerName);

[JsonDerivedType(typeof(Ready), "ready")]
[JsonDerivedType(typeof(CannotRead), "cannot_read")]
internal abstract record StorageSwitchReadiness
{
    private StorageSwitchReadiness()
    {
    }

    internal sealed record Ready : StorageSwitchReadiness;

    internal sealed record CannotRead(string Reason) : StorageSwitchReadiness;
}
