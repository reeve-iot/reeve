namespace Reeve.Application.Bootstrap;

public sealed record ReplicaRefusal(string ReplicaId, string Reason, DateTimeOffset AtUtc, bool Recent);

public static class BootRefusal
{
    public const string ReasonPrefix = "[window] ";

    public static readonly TimeSpan RecentFor = TimeSpan.FromMinutes(10);

    public static bool IsRefusal(string? lastFailureReason) =>
        lastFailureReason is not null && lastFailureReason.StartsWith(ReasonPrefix, StringComparison.Ordinal);

    public static ReplicaRefusal? Latest(ReplicaBootStateRow row, DateTimeOffset now)
    {
        if (!IsRefusal(row.LastFailureReason) || row.LastFailureUtc is not { } at)
            return null;
        if (row.LastSuccessfulBootUtc is { } served && served > at)
            return null;
        return new ReplicaRefusal(row.ReplicaId, row.LastFailureReason![ReasonPrefix.Length..], at, at >= now - RecentFor);
    }
}
