using Reeve.Infrastructure.Plugins.Pools;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed class CapturingPoolLauncher : IPoolProcessLauncher
{
    private static readonly TimeSpan ExitGuard = TimeSpan.FromSeconds(60);

    private readonly DotnetPoolProcessLauncher inner = new();
    private readonly Lock gate = new();
    private readonly List<IPoolProcess> launched = [];
    private readonly List<IPoolProcess> heldKills = [];
    private readonly TaskCompletionSource killRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<(int Count, TaskCompletionSource Signal)> launchWaiters = [];
    private bool holdKills;

    public Task KillRequested => killRequested.Task;

    public void HoldKills()
    {
        lock (gate)
        {
            holdKills = true;
        }
    }

    public void ReleaseKills()
    {
        List<IPoolProcess> pending;
        lock (gate)
        {
            holdKills = false;
            pending = [.. heldKills];
            heldKills.Clear();
        }

        foreach (var process in pending)
        {
            process.Kill();
        }
    }

    public IReadOnlyList<IPoolProcess> Launched
    {
        get
        {
            lock (gate)
            {
                return launched.ToList();
            }
        }
    }

    public Task WaitForLaunchesAsync(int count)
    {
        lock (gate)
        {
            if (launched.Count >= count)
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            launchWaiters.Add((count, signal));
            return signal.Task;
        }
    }

    public IPoolProcess Launch(PoolLaunchRequest request, Action<string> onOutputLine)
    {
        var process = new KillHoldingProcess(inner.Launch(request, onOutputLine), this);
        lock (gate)
        {
            launched.Add(process);
            foreach (var waiter in launchWaiters.Where(waiter => launched.Count >= waiter.Count).ToList())
            {
                launchWaiters.Remove(waiter);
                waiter.Signal.TrySetResult();
            }
        }

        return process;
    }

    public async Task KillAllAndWaitAsync()
    {
        KillAll();
        var exited = Task.WhenAll(Launched.Select(process => process.Exited));
        try
        {
            await exited.WaitAsync(ExitGuard);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"{Launched.Count(process => !process.Exited.IsCompleted)} pool process(es) had not exited {ExitGuard.TotalSeconds:0} s after they were killed.");
        }
    }

    public void KillAll()
    {
        ReleaseKills();
        foreach (var process in Launched)
        {
            try
            {
                if (!process.Exited.IsCompleted)
                {
                    process.Kill();
                }
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }
        }
    }

    private bool TryHold(IPoolProcess process)
    {
        lock (gate)
        {
            if (!holdKills)
            {
                return false;
            }

            heldKills.Add(process);
        }

        killRequested.TrySetResult();
        return true;
    }

    private sealed class KillHoldingProcess(IPoolProcess inner, CapturingPoolLauncher owner) : IPoolProcess
    {
        public int ProcessId => inner.ProcessId;

        public Stream FromPool => inner.FromPool;

        public Stream ToPool => inner.ToPool;

        public Task<int> Exited => inner.Exited;

        public IReadOnlyList<string> LastOutputLines => inner.LastOutputLines;

        public long DroppedOutputLines => inner.DroppedOutputLines;

        public void Kill()
        {
            if (!owner.TryHold(inner))
            {
                inner.Kill();
            }
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
