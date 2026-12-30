using System.Text.Json;
using Microsoft.Extensions.Logging;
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
        DateTimeOffset? lateReportAtUtc,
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
            SourceTimestampUtc: lateReportAtUtc ?? capturedAtUtc);

        return feed.PublishAsync(snapshot, cancellationToken);
    }
}

internal static partial class HelperChangePublishing
{
    public static async Task TryPublishAsync(
        this HelperChange change, InfrastructureDeviceStateFeed feed, Guid helperId, DateTimeOffset? lateReportAtUtc,
        ILogger logger)
    {
        try
        {
            await HelperEventState.EmitChangeAsync(
                feed, helperId, change.Name, change.AttachedDeviceId, change.PreviousValue, change.NewValue,
                change.CapturedAtUtc, lateReportAtUtc, CancellationToken.None);
        }
        catch (Exception exception)
        {
            LogEventFailed(logger, exception, helperId);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The change event of helper {HelperId} could not be published.")]
    private static partial void LogEventFailed(ILogger logger, Exception exception, Guid helperId);
}
