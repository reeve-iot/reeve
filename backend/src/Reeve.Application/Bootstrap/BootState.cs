namespace Reeve.Application.Bootstrap;

public sealed record BootState(
    int ConsecutiveFailures,
    DateTimeOffset? LastSuccessfulBootUtc,
    DateTimeOffset? LastFailureUtc,
    string? LastFailureReason)
{
    public static BootState Fresh => new(0, null, null, null);
}
