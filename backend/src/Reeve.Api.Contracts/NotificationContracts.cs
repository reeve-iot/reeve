using Reeve.Contracts.Automations;

namespace Reeve.Contracts;

/// <summary>One stored message to the signed-in user.</summary>
public sealed record UserNotificationResponse(long Id, string Title, string Message, string Level, DateTimeOffset CreatedAtUtc)
{
    /// <summary>The detection the message is about, or null when it is about nothing visual.</summary>
    public CameraNotificationMedia? CameraMedia { get; init; }
}

/// <summary>The newest messages after the id a client asked for, oldest first. A request without an id returns no items
/// and only the latest id, which is where a new client starts to read.</summary>
public sealed record UserNotificationListResponse(IReadOnlyList<UserNotificationResponse> Items, long LatestId);
