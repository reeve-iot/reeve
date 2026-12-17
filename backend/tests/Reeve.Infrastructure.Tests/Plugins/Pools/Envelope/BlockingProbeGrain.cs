using Orleans;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;

public interface IBlockingProbeGrain : IGrainWithStringKey
{
    Task Block();
}

public sealed class BlockingProbeGrain : Grain, IBlockingProbeGrain
{
    public Task Block() => BlockingProbeGate.Signal.Task;
}

public static class BlockingProbeGate
{
    public static TaskCompletionSource Signal { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}
