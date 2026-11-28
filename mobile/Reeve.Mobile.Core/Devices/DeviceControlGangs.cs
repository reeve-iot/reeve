using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Mobile.Core.Devices;

public sealed record DeviceControlGang(int Index, string ControlId, string Title, string Subtitle, bool IsOn, bool Controllable);

public static class DeviceControlGangs
{
    public static bool IsChannelDeviceType(string? deviceType) => Normalize(deviceType) is "switch" or "outlet";

    public static IReadOnlyList<DeviceControlGang> Resolve(
        Guid deviceId,
        string? deviceType,
        string friendlyName,
        string? roomName,
        CapabilityAvailabilityDescriptor? descriptor,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? canonicalState)
    {
        var type = Normalize(deviceType);
        if (!IsChannelDeviceType(type))
        {
            return [];
        }

        var entry = descriptor?.Capabilities.FirstOrDefault(item =>
            item.Kind == CapabilityKind.Channel &&
            item.Key.Equals($"{type}.channels", StringComparison.OrdinalIgnoreCase));
        if (entry is null)
        {
            return [];
        }

        var channels = CanonicalChannels.GetCanonicalChannels(entry, canonicalState);
        var isSingleGang = channels.Count == 1;
        var names = ChannelNaming.Resolve(channels.Select(channel => (string?)channel.Label).ToArray());

        return channels
            .Select((channel, position) => new DeviceControlGang(
                channel.Index,
                FormatControlId(deviceId, channel.Index),
                isSingleGang ? friendlyName : names[position].Text,
                isSingleGang ? roomName ?? string.Empty : friendlyName,
                channel.IsOn,
                channel.Controllable))
            .ToArray();
    }

    public static string? ResolveChannelToggleKey(string? deviceType, int? channelIndex)
    {
        var type = Normalize(deviceType);
        if (!IsChannelDeviceType(type) || channelIndex is not int index)
        {
            return null;
        }

        return $"{type}.channels[{index}].isOn";
    }

    public static string FormatControlId(Guid deviceId, int channelIndex) => $"{deviceId}:ch{channelIndex}";

    public static bool TryParseControlId(string controlId, out Guid deviceId, out int? channelIndex)
    {
        channelIndex = null;

        var separator = controlId.IndexOf(":ch", StringComparison.Ordinal);
        if (separator < 0)
        {
            return Guid.TryParse(controlId, out deviceId);
        }

        var guidPart = controlId[..separator];
        var indexPart = controlId[(separator + 3)..];
        if (Guid.TryParse(guidPart, out deviceId) &&
            int.TryParse(indexPart, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsedIndex))
        {
            channelIndex = parsedIndex;
            return true;
        }

        return false;
    }

    private static string Normalize(string? deviceType) => deviceType?.Trim().ToLowerInvariant() ?? string.Empty;
}
