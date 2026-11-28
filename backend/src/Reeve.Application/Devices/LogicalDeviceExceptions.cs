namespace Reeve.Application.Devices;

public sealed class BasicTilePreferencesRejectedException(Guid logicalDeviceId, string reason, Exception? innerException = null)
    : Exception(reason, innerException)
{
    public Guid LogicalDeviceId { get; } = logicalDeviceId;
    public string Reason { get; } = reason;
}

public sealed class AverageTemperatureExclusionRejectedException(Guid logicalDeviceId)
    : Exception("This device reports no temperature, so there is nothing to keep out of the average.")
{
    public Guid LogicalDeviceId { get; } = logicalDeviceId;
}

public sealed class LogicalDeviceNotFoundException(Guid logicalDeviceId, Exception? innerException = null)
    : Exception($"Logical device '{logicalDeviceId}' was not found.", innerException)
{
    public Guid LogicalDeviceId { get; } = logicalDeviceId;
}

public sealed class LogicalDeviceMergeRejectedException(Guid targetId, Guid sourceId, string reason, Exception? innerException = null)
    : Exception($"Merge of logical device '{sourceId}' into '{targetId}' was rejected: {reason}", innerException)
{
    public Guid TargetId { get; } = targetId;
    public Guid SourceId { get; } = sourceId;
    public string Reason { get; } = reason;
}

public sealed class LogicalDeviceDetachRejectedException(Guid logicalDeviceId, Guid sourceId, string reason, Exception? innerException = null)
    : Exception($"Detaching source '{sourceId}' from logical device '{logicalDeviceId}' was rejected: {reason}", innerException)
{
    public Guid LogicalDeviceId { get; } = logicalDeviceId;
    public Guid SourceId { get; } = sourceId;
    public string Reason { get; } = reason;
}

public sealed class LogicalDeviceRemoveRejectedException(Guid logicalDeviceId, string reason, Exception? innerException = null)
    : Exception(reason, innerException)
{
    public Guid LogicalDeviceId { get; } = logicalDeviceId;
    public string Reason { get; } = reason;
}

public sealed class DeviceSourceNotFoundException(Guid logicalDeviceId, Guid sourceId, Exception? innerException = null)
    : Exception($"Source '{sourceId}' was not found in logical device '{logicalDeviceId}'.", innerException)
{
    public Guid LogicalDeviceId { get; } = logicalDeviceId;
    public Guid SourceId { get; } = sourceId;
}

public sealed class MergeSuggestionNotFoundException(Guid suggestionId, Exception? innerException = null)
    : Exception($"Merge suggestion '{suggestionId}' was not found.", innerException)
{
    public Guid SuggestionId { get; } = suggestionId;
}

public sealed class InvalidLogicalDeviceOperationException(Guid logicalDeviceId, string reason, Exception? innerException = null)
    : Exception($"Invalid operation on logical device '{logicalDeviceId}': {reason}", innerException)
{
    public Guid LogicalDeviceId { get; } = logicalDeviceId;
    public string Reason { get; } = reason;
}

public sealed class LogicalDeviceForbiddenException(Guid logicalDeviceId, Guid userId)
    : Exception($"User '{userId}' is not authorized to perform this operation on logical device '{logicalDeviceId}'.")
{
    public Guid LogicalDeviceId { get; } = logicalDeviceId;
    public Guid UserId { get; } = userId;
}
