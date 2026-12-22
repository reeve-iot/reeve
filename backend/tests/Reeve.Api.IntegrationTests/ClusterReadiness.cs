using Microsoft.Extensions.DependencyInjection;
using Reeve.Cluster;

namespace Reeve.Api.IntegrationTests;

internal static class ClusterReadiness
{
    private static readonly TimeSpan Bound = TimeSpan.FromMinutes(2);

    public static Task WaitUntilServingAsync(this IServiceProvider services) => services.WaitUntilAsync(ReplicaPhase.Serving);

    public static async Task WaitUntilAsync(this IServiceProvider services, ReplicaPhase wanted)
    {
        var phase = services.GetRequiredService<IReplicaPhase>();
        using var deadline = new CancellationTokenSource(Bound);
        var seen = phase.Current;
        while (seen != wanted)
        {
            try
            {
                seen = await phase.WaitForChangeAsync(seen, deadline.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"The replica did not reach {wanted}: it is {phase.Current}.");
            }
        }
    }
}
