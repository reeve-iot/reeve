using System.Text.Json;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Helpers;

public sealed record HelperEventState(
    string SourceType,
    string SourceExternalId,
    string PropertyKey,
    string PreviousValue,
    string NewValue,
    string HelperName,
    Guid? AttachedToLogicalDeviceId)
{
    private static readonly JsonSerializerOptions DeserializeOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public static bool TryParse(string? stateJson, out HelperEventState? state)
    {
        state = null;
        if (string.IsNullOrWhiteSpace(stateJson))
        {
            return false;
        }

        try
        {
            state = JsonSerializer.Deserialize<HelperEventState>(stateJson, DeserializeOptions);
            return state is not null;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static Task EmitChangeAsync(
        InfrastructureDeviceStateFeed feed,
        Guid helperId,
        string helperName,
        Guid? attachedToLogicalDeviceId,
        string previousValue,
        string newValue,
        DateTimeOffset capturedAtUtc,
        CancellationToken cancellationToken)
    {
        var sourceExternalId = HelperEventConstants.BuildSourceId(helperId);

        var envelope = new HelperEventState(
            HelperEventConstants.SourceType,
            sourceExternalId,
            "value",
            previousValue,
            newValue,
            helperName,
            attachedToLogicalDeviceId);

        var snapshot = new DeviceStateSnapshot(
            LogicalDeviceId: helperId,
            SourceId: sourceExternalId,
            StateJson: JsonSerializer.Serialize(envelope),
            CapturedAtUtc: capturedAtUtc,
            SourceTimestampUtc: capturedAtUtc);

        return feed.PublishAsync(snapshot, cancellationToken);
    }
}
