using Reeve.Contracts;

namespace Reeve.Application.Locations;

public sealed class LocationReporterLimitException(int limit)
    : Exception($"This account already has {limit} location reporters. Delete a presence device it no longer uses before reporting from another one.")
{
    public const string ErrorCode = LocationErrorCodes.ReporterLimitReached;

    public int Limit { get; } = limit;
}
