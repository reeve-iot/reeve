namespace Reeve.Infrastructure.BusinessEvents;

internal static class RetryPauses
{
    private static readonly TimeSpan[] Pauses =
        [.. new[] { 1, 5, 15, 60, 300 }.Select(seconds => TimeSpan.FromSeconds(seconds))];

    public static TimeSpan After(int earlierFailures) => Pauses[Math.Min(earlierFailures, Pauses.Length - 1)];
}
