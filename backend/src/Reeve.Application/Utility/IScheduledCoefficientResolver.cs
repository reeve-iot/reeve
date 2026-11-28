using Reeve.Domain.Entities;

namespace Reeve.Application.Utility;

public sealed record CoefficientResolutionResult(double Value, IReadOnlyList<string> Warnings);

public interface IScheduledCoefficientResolver
{
    CoefficientResolutionResult Resolve(
        TariffVariable variable,
        IReadOnlyList<ScheduledCoefficientRule> rules,
        DateTimeOffset at,
        TimeZoneInfo homeZone);

    IReadOnlyList<DateTimeOffset> SplitIntoBuckets(
        DateTimeOffset from,
        DateTimeOffset to,
        IReadOnlyList<ScheduledCoefficientRule> rules,
        TimeZoneInfo homeZone,
        CancellationToken ct);
}
