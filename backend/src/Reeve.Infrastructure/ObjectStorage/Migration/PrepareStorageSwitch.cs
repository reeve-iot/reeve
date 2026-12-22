using Orleans;

namespace Reeve.Infrastructure.ObjectStorage.Migration;

[GenerateSerializer, Immutable, Alias("reeve.storage.PrepareStorageSwitch")]
internal sealed record PrepareStorageSwitch(
    [property: Id(0)] Guid SwitchId,
    [property: Id(1)] string? Folder,
    [property: Id(2)] string? MarkerName);

[GenerateSerializer, Immutable, Alias("reeve.storage.StorageSwitchReadiness")]
internal abstract record StorageSwitchReadiness
{
    private StorageSwitchReadiness()
    {
    }

    [GenerateSerializer, Immutable, Alias("reeve.storage.StorageSwitchReadiness.Ready")]
    internal sealed record Ready : StorageSwitchReadiness;

    [GenerateSerializer, Immutable, Alias("reeve.storage.StorageSwitchReadiness.CannotRead")]
    internal sealed record CannotRead([property: Id(0)] string Reason) : StorageSwitchReadiness;
}
