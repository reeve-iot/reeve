using Reeve.Infrastructure.Plugins.Pools;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed class CapturingPoolLauncher : IPoolProcessLauncher
{
    private static readonly TimeSpan ExitGuard = TimeSpan.FromSeconds(60);

    private readonly DotnetPoolProcessLauncher inner = new();
    private readonly Lock gate = new();
    private readonly List<IPoolProcess> launched = [];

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

    public IPoolProcess Launch(PoolLaunchRequest request, Action<string> onOutputLine)
    {
        var process = inner.Launch(request, onOutputLine);
        lock (gate)
        {
            launched.Add(process);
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
}
