using System.Diagnostics;
using System.Runtime.CompilerServices;
using Reeve.Infrastructure.IntegrationTests.Devices.Grains;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

internal static class SinkFlushWait
{
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(10);

    public static async Task WaitForSinkFlushAsync(
        this InfrastructureDeviceEventSink sink,
        [CallerMemberName] string? caller = null,
        [CallerLineNumber] int line = 0)
    {
        await sink.WaitForSinkDrainAsync(caller, line);
        await SharedDeviceSilo.FlushAsync();
        await sink.History.FlushAsync(CancellationToken.None);
    }

    public static async Task WaitForSinkDrainAsync(
        this InfrastructureDeviceEventSink sink,
        [CallerMemberName] string? caller = null,
        [CallerLineNumber] int line = 0)
    {
        ArgumentNullException.ThrowIfNull(sink);

        var elapsed = Stopwatch.StartNew();
        while (sink.PendingStateUpdateCount > 0)
        {
            if (elapsed.Elapsed > DrainTimeout)
            {
                throw new TimeoutException(
                    $"InfrastructureDeviceEventSink did not flush within {DrainTimeout.TotalSeconds:0.#}s: " +
                    $"{sink.PendingStateUpdateCount} state update(s) still pending (waited at {caller}, line {line}). " +
                    "The background batch loop never processed them — it is stalled or faulted, not merely slow.");
            }

            await Task.Delay(PollInterval);
        }
    }
}
