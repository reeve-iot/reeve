namespace Reeve.Infrastructure.Locations;

internal static class LocationCaptureTime
{
    private static readonly TimeSpan MaxFutureSkew = TimeSpan.FromMinutes(5);

    private static readonly DateTimeOffset EarliestCaptureTime = DateTimeOffset.UnixEpoch;

    public static DateTimeOffset Resolve(DateTimeOffset recordedAtUtc, DateTimeOffset? sentAtUtc, DateTimeOffset now)
    {
        if (recordedAtUtc != default && sentAtUtc is { } sentAt)
        {
            var age = sentAt - recordedAtUtc;
            if (age <= TimeSpan.Zero)
                return now;

            return age < now - EarliestCaptureTime ? now - age : EarliestCaptureTime;
        }

        if (recordedAtUtc == default || recordedAtUtc > now + MaxFutureSkew)
            return now;

        return recordedAtUtc;
    }
}
