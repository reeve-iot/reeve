using Reeve.Application.Automations;
using Reeve.Application.Devices.ModelFindings;

namespace Reeve.Infrastructure.Devices.ModelFindings;

internal sealed class WalkedReferences(string objectType, Guid objectId, Func<Guid, string?> typeOf)
{
    private readonly Dictionary<(string Reference, Guid DeviceId), DeviceReference> references = new();

    public IReadOnlyList<DeviceReference> Result() => references.Values.ToArray();

    public void Add(BlockUse use, Func<string, string?, string> nameOf)
    {
        foreach (var device in use.Devices)
        {
            if (device.Param is { } deviceParam)
            {
                Put(nameOf(deviceParam, null), device.Id, null, false);
                foreach (var key in use.Keys.Where(key => IsCanonical(device.Id, key.Key)))
                    Put(nameOf(deviceParam, key.Key), device.Id, key.Key, use.IsWrite);
                continue;
            }

            foreach (var key in use.Keys.Where(key => key.Param is not null && IsCanonical(device.Id, key.Key)))
                Put(nameOf(key.Param!, key.Key), device.Id, key.Key, use.IsWrite);
        }

        foreach (var target in use.Targets)
            if (target.Param is { } targetParam)
                PutTarget(key => nameOf(targetParam, key), target.Target, use.IsWrite);
    }

    public void PutTarget(Func<string?, string> nameOf, PropertyRef target, bool write)
    {
        if (IsCanonical(target.DeviceId, target.Key))
            Put(nameOf(target.Key), target.DeviceId, target.Key, write);
        else
            Put(nameOf(null), target.DeviceId, null, false);
    }

    public void Put(string name, Guid deviceId, string? key, bool write)
    {
        var kind = key is null ? DeviceReferenceKind.Device : write ? DeviceReferenceKind.Write : DeviceReferenceKind.StateRead;
        var reference = DeviceModelReference.Bound(name);
        if (references.TryGetValue((reference, deviceId), out var held) && (held.Kind == DeviceReferenceKind.Write || kind != DeviceReferenceKind.Write))
            return;
        references[(reference, deviceId)] = new DeviceReference(objectType, objectId, reference, deviceId, key, null, null, kind);
    }

    private bool IsCanonical(Guid deviceId, string key) => typeOf(deviceId) is { } type && SceneActionReferenceSource.IsCanonicalKey(type, key);
}
