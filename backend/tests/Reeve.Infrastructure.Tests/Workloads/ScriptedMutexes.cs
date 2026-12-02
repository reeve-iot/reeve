using System.Collections.Concurrent;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Workloads;

internal sealed class ScriptedMutexProvider : IClusterMutexProvider
{
    private readonly ConcurrentQueue<ScriptedMutex?> answers = new();

    public ConcurrentQueue<(string Key, CancellationToken Token)> Asked { get; } = new();

    public Exception? Failure { get; set; }

    public void Answer(ScriptedMutex? mutex) => answers.Enqueue(mutex);

    public Task<IClusterMutex?> TryAcquireAsync(string key, CancellationToken cancellationToken = default)
    {
        Asked.Enqueue((key, cancellationToken));
        if (Failure is { } failure)
        {
            return Task.FromException<IClusterMutex?>(failure);
        }

        return Task.FromResult<IClusterMutex?>(answers.TryDequeue(out var mutex) ? mutex : null);
    }
}

internal sealed class ScriptedMutex(string key) : IClusterMutex
{
    private readonly CancellationTokenSource lost = new();
    private int disposals;
    private TimeSpan? remaining;

    public string Key { get; } = key;

    public string Token => "scripted";

    public bool Valid { get; set; } = true;

    public int Disposals => Volatile.Read(ref disposals);

    public CancellationToken Lost => Disposals > 0 ? throw new ObjectDisposedException(nameof(ScriptedMutex)) : lost.Token;

    public TimeSpan RemainingValidity
    {
        get => lost.IsCancellationRequested || !Valid ? TimeSpan.Zero : remaining ?? TimeSpan.FromSeconds(27);
        set => remaining = value;
    }

    public void Lose() => lost.Cancel();

    public Task<bool> IsValidAsync(CancellationToken cancellationToken = default) => Task.FromResult(Valid && !lost.IsCancellationRequested);

    public ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref disposals);
        lost.Cancel();
        return ValueTask.CompletedTask;
    }
}
