using Microsoft.AspNetCore.SignalR.Client;

namespace Reeve.Mobile.Core.Services;

public sealed class DeviceHubRetryPolicy : IRetryPolicy
{
    private static readonly TimeSpan[] Schedule =
    [
        TimeSpan.Zero,
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(30),
    ];

    public static readonly TimeSpan SteadyStateDelay = TimeSpan.FromSeconds(60);

    public TimeSpan? NextRetryDelay(RetryContext retryContext)
    {
        var attempt = retryContext.PreviousRetryCount;
        return attempt >= 0 && attempt < Schedule.Length ? Schedule[attempt] : SteadyStateDelay;
    }
}
