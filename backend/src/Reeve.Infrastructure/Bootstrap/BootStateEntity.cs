namespace Reeve.Infrastructure.Bootstrap;

public sealed class BootStateEntity
{
    public bool Singleton { get; set; } = true;

    public int ConsecutiveFailures { get; set; }

    public DateTimeOffset? LastSuccessfulBootUtc { get; set; }

    public DateTimeOffset? LastFailureUtc { get; set; }

    public string? LastFailureReason { get; set; }
}
