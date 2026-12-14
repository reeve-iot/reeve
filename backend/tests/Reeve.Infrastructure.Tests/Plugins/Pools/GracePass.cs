using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

internal static class GracePass
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    public static async Task PassAsync(PoolReplicaDirectory directory, ObservedTimeProvider clock, ClockSteps steps, TimeSpan remaining, PoolReplica lost)
    {
        await EveryPublishedSessionAnswersAsync(directory);
        await steps.PassAsync(clock, remaining);
        await Within(WhenCancelled(lost.Lost), $"pool '{lost.PoolId}' to be marked lost at the end of the grace");
    }

    public static async Task EveryPublishedSessionAnswersAsync(PoolReplicaDirectory directory)
    {
        foreach (var replica in directory.Published)
        {
            await Within(
                replica.Caller.CallAsync(
                    PoolTargets.Ping, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolPingResponse, default, CancellationToken.None),
                $"pool '{replica.PoolId}' to answer a call between two steps of the clock");
        }
    }

    public static Task WhenCancelled(CancellationToken token)
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        token.Register(() => cancelled.TrySetResult());
        return cancelled.Task;
    }

    public static async Task Within(Task task, string waitedFor)
    {
        try
        {
            await task.WaitAsync(Guard);
        }
        catch (TimeoutException timeout)
        {
            throw new TimeoutException($"Waited {Guard.TotalSeconds:0} s for {waitedFor}.", timeout);
        }
    }

    public static async Task<T> Within<T>(Task<T> task, string waitedFor)
    {
        await Within((Task)task, waitedFor);
        return task.Result;
    }
}
