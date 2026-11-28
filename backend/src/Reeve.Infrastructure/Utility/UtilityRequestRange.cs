namespace Reeve.Infrastructure.Utility;

internal static class UtilityRequestRange
{
    internal static readonly TimeSpan MaxSpan = TimeSpan.FromDays(1830);

    internal static void Validate(DateTimeOffset fromUtc, DateTimeOffset toUtc)
    {
        if (fromUtc >= toUtc)
        {
            throw new ArgumentException("FromUtc must be before ToUtc.");
        }

        if (toUtc - fromUtc > MaxSpan)
        {
            throw new ArgumentException(
                $"The requested range spans {(toUtc - fromUtc).TotalDays:N0} days, which exceeds the maximum of {MaxSpan.TotalDays:N0} days. Narrow the range.");
        }
    }
}
