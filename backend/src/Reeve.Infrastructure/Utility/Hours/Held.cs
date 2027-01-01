namespace Reeve.Infrastructure.Utility.Hours;

internal abstract record Held
{
    private Held()
    {
    }

    public DateTimeOffset Until(DateTimeOffset now, DateTimeOffset? lastReadingAtUtc) => this switch
    {
        Now => now,
        LastHeard heard => Latest(heard.CapturedAtUtc, lastReadingAtUtc) ?? now,
        _ => throw new InvalidOperationException($"Unknown hold {GetType().Name}.")
    };

    private static DateTimeOffset? Latest(DateTimeOffset? first, DateTimeOffset? second) =>
        first is null || second > first ? second : first;

    public sealed record Now : Held;

    public sealed record LastHeard(DateTimeOffset? CapturedAtUtc) : Held;
}
