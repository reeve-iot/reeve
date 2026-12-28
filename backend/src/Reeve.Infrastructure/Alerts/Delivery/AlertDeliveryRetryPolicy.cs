using Reeve.Domain;

namespace Reeve.Infrastructure.Alerts.Delivery;

public static class AlertDeliveryRetryPolicy
{
    private static readonly TimeSpan[] Delays =
    [
        TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(10),
        TimeSpan.FromMinutes(30)
    ];

    public static TimeSpan BackoffForAttempt(int attempts)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attempts, 1);
        return Delays[Math.Min(attempts, Delays.Length) - 1];
    }

    public static string FormatError(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var value = $"{exception.GetType().Name}: {exception.Message}";
        return BoundedText.Cap(value, 2000);
    }
}
