using System.Text.Json;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Blueprints;

public sealed class BlueprintBindingValidator(IBlueprintEntityResolver entityResolver)
{
    private static readonly IReadOnlyDictionary<string, CapabilityKind?> EmptyCapabilities =
        new Dictionary<string, CapabilityKind?>();

    public async Task<BindingValidationResult> ValidateAsync(
        string blueprintId,
        IReadOnlyList<BlueprintInputDefinition> inputDefinitions,
        IReadOnlyDictionary<string, object?> bindings,
        Guid homeId,
        CancellationToken cancellationToken = default)
    {
        var deviceIds = new HashSet<Guid>();
        var roomIds = new HashSet<Guid>();
        var capabilityDeviceIds = new HashSet<Guid>();

        foreach (var input in inputDefinitions)
        {
            if (!bindings.TryGetValue(input.Name, out var bound) || bound == null)
                continue;

            var strVal = ExtractString(bound);
            if (string.IsNullOrWhiteSpace(strVal))
                continue;

            switch (input.Selector)
            {
                case DeviceSelector devSelector:
                    if (Guid.TryParse(strVal, out var dId))
                    {
                        deviceIds.Add(dId);

                        if (!string.IsNullOrWhiteSpace(devSelector.Capability))
                            capabilityDeviceIds.Add(dId);
                    }
                    break;
                case CapabilitySelector:
                    break;
                case RoomSelector:
                    if (Guid.TryParse(strVal, out var rId)) roomIds.Add(rId);
                    break;
            }
        }

        foreach (var input in inputDefinitions.Where(i => i.Selector is CapabilitySelector))
        {
            var capSel = (CapabilitySelector)input.Selector;
            if (bindings.TryGetValue(capSel.DeviceInputName, out var depBound))
            {
                var depStr = ExtractString(depBound);
                if (!string.IsNullOrWhiteSpace(depStr) && Guid.TryParse(depStr, out var depId))
                    capabilityDeviceIds.Add(depId);
            }
        }

        deviceIds.UnionWith(capabilityDeviceIds);

        var existingDevices = await entityResolver.GetDevicesByIdsAsync(homeId, deviceIds, cancellationToken);
        var existingRooms = await entityResolver.GetRoomsByIdsAsync(homeId, roomIds, cancellationToken);
        var deviceCapabilities = await entityResolver.GetDeviceCapabilitiesAsync(homeId, capabilityDeviceIds, cancellationToken);

        var errors = new List<BindingValidationError>();

        foreach (var input in inputDefinitions)
        {
            bindings.TryGetValue(input.Name, out var bound);

            if (bound == null || (bound is string s && string.IsNullOrWhiteSpace(s)))
            {
                if (input.Required && input.Default == null)
                {
                    errors.Add(new BindingValidationError(input.Name, "input.required"));
                    continue;
                }
                continue;
            }

            var schemaError = BlueprintInputSchemaValidator.ValidateBindingValue(input, bound);
            if (schemaError != null)
            {
                errors.Add(new BindingValidationError(input.Name, schemaError));
                continue;
            }

            switch (input.Selector)
            {
                case DeviceSelector devSel:
                {
                    var strVal = ExtractString(bound)!;
                    if (!Guid.TryParse(strVal, out var devId) || !existingDevices.ContainsKey(devId))
                    {
                        errors.Add(new BindingValidationError(input.Name, "device.missing",
                            $"device '{strVal}' does not exist in home"));
                        break;
                    }

                    var device = existingDevices[devId];

                    if (!string.IsNullOrWhiteSpace(devSel.Capability))
                    {
                        var caps = deviceCapabilities.TryGetValue(devId, out var c) ? c : EmptyCapabilities;
                        if (!caps.ContainsKey(devSel.Capability))
                        {
                            errors.Add(new BindingValidationError(input.Name, "device.capability.missing",
                                $"device '{strVal}' does not have capability '{devSel.Capability}'"));
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(devSel.DeviceType))
                    {
                        if (!string.Equals(device.DeviceType, devSel.DeviceType, StringComparison.OrdinalIgnoreCase))
                        {
                            errors.Add(new BindingValidationError(input.Name, "device.type.mismatch",
                                $"device '{strVal}' is type '{device.DeviceType}', expected '{devSel.DeviceType}'"));
                        }
                    }

                    break;
                }

                case CapabilitySelector capSel:
                {
                    var capabilityKey = ExtractString(bound);
                    if (string.IsNullOrWhiteSpace(capabilityKey)) break;

                    if (!bindings.TryGetValue(capSel.DeviceInputName, out var depBound))
                        break;

                    var depStr = ExtractString(depBound);
                    if (!Guid.TryParse(depStr, out var depDevId) || !existingDevices.ContainsKey(depDevId))
                        break;

                    var caps = deviceCapabilities.TryGetValue(depDevId, out var dc) ? dc : EmptyCapabilities;

                    var isChannelMember = CanonicalPropertyKey.TryParse(capabilityKey, out var channelRoot, out _, out _);
                    var lookupKey = isChannelMember ? $"{channelRoot}.channels" : capabilityKey;

                    if (!caps.ContainsKey(lookupKey))
                    {
                        errors.Add(new BindingValidationError(input.Name, "device.capability.missing",
                            $"device does not have capability '{capabilityKey}'"));
                        break;
                    }

                    if (capSel.RequiredCapabilityKinds is { } requiredKinds)
                    {
                        CapabilityKind? boundKind = isChannelMember
                            ? CapabilityKind.Toggle
                            : (caps.TryGetValue(capabilityKey, out var k) ? k : null);

                        if (boundKind is { } effectiveKind && !requiredKinds.Contains(effectiveKind))
                        {
                            errors.Add(new BindingValidationError(input.Name, "device.capability.kind_mismatch",
                                $"capability '{capabilityKey}' is {effectiveKind}, but this input requires a {string.Join(" or ", requiredKinds)} capability"));
                        }
                    }

                    break;
                }

                case RoomSelector:
                {
                    var strVal = ExtractString(bound)!;
                    if (!Guid.TryParse(strVal, out var roomId) || !existingRooms.ContainsKey(roomId))
                    {
                        errors.Add(new BindingValidationError(input.Name, "room.missing",
                            $"room '{strVal}' does not exist in home"));
                    }
                    break;
                }
            }
        }

        return new BindingValidationResult(errors.Count == 0, errors.AsReadOnly());
    }

    private static string? ExtractString(object? value) => value switch
    {
        null => null,
        JsonElement je when je.ValueKind == JsonValueKind.String => je.GetString(),
        JsonElement je => je.GetRawText(),
        string s => s,
        _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)
    };
}

public sealed record BindingValidationResult(
    bool IsValid,
    IReadOnlyList<BindingValidationError> Errors);

public sealed record DeviceInfo(Guid Id, string? DeviceType);

public interface IBlueprintEntityResolver
{
    Task<IReadOnlyDictionary<Guid, DeviceInfo>> GetDevicesByIdsAsync(
        Guid homeId, IReadOnlySet<Guid> deviceIds, CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<Guid, bool>> GetRoomsByIdsAsync(
        Guid homeId, IReadOnlySet<Guid> roomIds, CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, CapabilityKind?>>> GetDeviceCapabilitiesAsync(
        Guid homeId, IReadOnlySet<Guid> deviceIds, CancellationToken cancellationToken = default);
}
