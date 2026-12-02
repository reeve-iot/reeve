using Reeve.Infrastructure.Plugins.Pools;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed class CapturingPoolLauncher : IPoolProcessLauncher
{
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
        await Task.WhenAll(Launched.Select(process => process.Exited)).WaitAsync(TimeSpan.FromSeconds(60));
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
