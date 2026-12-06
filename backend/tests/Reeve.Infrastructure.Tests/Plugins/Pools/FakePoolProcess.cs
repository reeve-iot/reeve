using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginHost.Protocol.Tests;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

internal sealed class FakePoolProcess(PoolLaunchRequest request, Action<string> onOutputLine, int processId) : IPoolProcess
{
    private readonly DuplexStreams streams = new();
    private readonly TaskCompletionSource<int> exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource killed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly PoolOutputTail tail = new();
    private int killCount;

    public PoolLaunchRequest Request { get; } = request;

    public int ProcessId { get; } = processId;

    public Stream FromPool => streams.AInput;

    public Stream ToPool => streams.AOutput;

    public Stream PoolInput => streams.BInput;

    public Stream PoolOutput => streams.BOutput;

    public Task<int> Exited => exited.Task;

    public IReadOnlyList<string> LastOutputLines => tail.Snapshot();

    public long DroppedOutputLines { get; set; }

    public Task Killed => killed.Task;

    public Task Disposed => disposed.Task;

    public int KillCount => Volatile.Read(ref killCount);

    public Exception? KillFailure { get; set; }

    public bool IgnoresKill { get; set; }

    public void Kill()
    {
        Interlocked.Increment(ref killCount);
        killed.TrySetResult();
        if (KillFailure is { } failure)
        {
            throw failure;
        }

        if (!IgnoresKill)
        {
            exited.TrySetResult(-1);
        }
    }

    public void Exit(int exitCode) => exited.TrySetResult(exitCode);

    public void EmitOutput(string line)
    {
        tail.Add(line);
        onOutputLine(line);
    }

    public void ClosePoolSide() => streams.BOutput.Dispose();

    public async ValueTask DisposeAsync()
    {
        await streams.AOutput.DisposeAsync();
        await streams.AInput.DisposeAsync();
        disposed.TrySetResult();
    }
}
