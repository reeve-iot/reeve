using Reeve.Infrastructure.Plugins.Pools;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

internal sealed class FakePoolLauncher : IPoolProcessLauncher
{
    private readonly object gate = new();
    private readonly List<PoolLaunchRequest> requests = [];
    private readonly List<TaskCompletionSource<FakePoolProcess>> launches = [];

    public Func<PoolLaunchRequest, Exception?>? Failure { get; set; }

    public Action<FakePoolProcess>? OnLaunched { get; set; }

    public IReadOnlyList<PoolLaunchRequest> Requests
    {
        get
        {
            lock (gate)
            {
                return [.. requests];
            }
        }
    }

    public Task<FakePoolProcess> LaunchNumberAsync(int number)
    {
        lock (gate)
        {
            while (launches.Count < number)
            {
                launches.Add(new TaskCompletionSource<FakePoolProcess>(TaskCreationOptions.RunContinuationsAsynchronously));
            }

            return launches[number - 1].Task;
        }
    }

    public IPoolProcess Launch(PoolLaunchRequest request, Action<string> onOutputLine)
    {
        int number;
        lock (gate)
        {
            requests.Add(request);
            number = requests.Count;
        }

        if (Failure?.Invoke(request) is { } failure)
        {
            throw failure;
        }

        var process = new FakePoolProcess(request, onOutputLine, 40000 + number);
        OnLaunched?.Invoke(process);
        Complete(number, process);
        return process;
    }

    private void Complete(int number, FakePoolProcess process)
    {
        TaskCompletionSource<FakePoolProcess> launch;
        lock (gate)
        {
            while (launches.Count < number)
            {
                launches.Add(new TaskCompletionSource<FakePoolProcess>(TaskCreationOptions.RunContinuationsAsynchronously));
            }

            launch = launches[number - 1];
        }

        launch.TrySetResult(process);
    }
}
