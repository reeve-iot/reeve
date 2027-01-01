namespace Reeve.Infrastructure.Utility.Hours;

internal abstract record Held
{
    private Held()
    {
    }

    public abstract DateTimeOffset Until(DateTimeOffset now, DateTimeOffset? lastReadingAtUtc);

    public sealed record Now : Held
    {
        public override DateTimeOffset Until(DateTimeOffset now, DateTimeOffset? lastReadingAtUtc) => now;
    }

    public sealed record LastHeard(DateTimeOffset? CapturedAtUtc) : Held
    {
        public override DateTimeOffset Until(DateTimeOffset now, DateTimeOffset? lastReadingAtUtc) =>
            Latest(CapturedAtUtc, lastReadingAtUtc) ?? now;

        private static DateTimeOffset? Latest(DateTimeOffset? first, DateTimeOffset? second) =>
            first is null || second > first ? second : first;
    }
}
