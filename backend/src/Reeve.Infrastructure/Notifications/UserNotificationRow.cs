namespace Reeve.Infrastructure.Notifications;

public sealed class UserNotificationRow
{
    public long Id { get; set; }
    public Guid UserId { get; set; }
    public string Title { get; set; } = null!;
    public string Message { get; set; } = null!;
    public string Level { get; set; } = null!;
    public string? CameraMediaJson { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
}
