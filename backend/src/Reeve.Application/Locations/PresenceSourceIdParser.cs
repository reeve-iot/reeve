using Reeve.Contracts;

namespace Reeve.Application.Locations;

public readonly record struct ParsedPresenceSourceId(Guid UserId, DeviceKind DeviceKind, bool HasDefaultLabel, string LabelSuffix);

public static class PresenceSourceIdParser
{
    private const string DefaultLabelSuffix = "default";

    public static bool TryParse(string? sourceId, out ParsedPresenceSourceId parsed)
    {
        parsed = default;

        if (string.IsNullOrEmpty(sourceId))
        {
            return false;
        }

        var firstSeparator = sourceId.IndexOf('_');
        if (firstSeparator <= 0)
        {
            return false;
        }

        var secondSeparator = sourceId.IndexOf('_', firstSeparator + 1);
        if (secondSeparator < 0)
        {
            return false;
        }

        var kindSegment = sourceId[..firstSeparator];
        if (!Enum.TryParse<DeviceKind>(kindSegment, ignoreCase: true, out var deviceKind)
            || !Enum.IsDefined(deviceKind))
        {
            return false;
        }

        var userSegment = sourceId[(firstSeparator + 1)..secondSeparator];
        if (!Guid.TryParse(userSegment, out var userId) || userId == Guid.Empty)
        {
            return false;
        }

        var labelSuffix = sourceId[(secondSeparator + 1)..];
        parsed = new ParsedPresenceSourceId(
            userId,
            deviceKind,
            string.Equals(labelSuffix, DefaultLabelSuffix, StringComparison.Ordinal),
            labelSuffix);
        return true;
    }
}
